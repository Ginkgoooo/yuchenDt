using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace yuchenDt.Deploy;

internal enum ApiProxyPathMode
{
    PreservePrefix = 1,
    StripPrefix = 2
}

internal sealed record CheckedNginxConfiguration(string ConfigPath, string MimeTypesPath, string CheckPrefix, string Diagnostics);

internal sealed class NginxConfiguration(string packageRoot)
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);

    private readonly NginxTemplate _template = new(packageRoot);

    internal string Generate(string deploymentRoot, ApiProxyPathMode apiPathMode, DeploymentPorts ports)
    {
        var distRoot = Path.Combine(LocalPath.Normalize(deploymentRoot), "dist");
        if (distRoot.Any(character => (character is '$' or '"') || char.IsControl(character)))
            throw new ArgumentException("Nginx 的静态目录路径不能包含美元符号、双引号或控制字符。");

        var upstream = FormattableString.Invariant($"http://127.0.0.1:{ports.Backend}");
        var proxyTarget = apiPathMode switch
        {
            ApiProxyPathMode.PreservePrefix => upstream,
            ApiProxyPathMode.StripPrefix => upstream + "/",
            _ => throw new ArgumentOutOfRangeException(nameof(apiPathMode), "须明确选择是否保留 /api 前缀。")
        };

        // 由模板决定 listen；确认后地址或端口变化，不能用原先的预检结果继续部署。
        return _template.ReadForDeployment(ports.Frontend)
            .Replace(NginxTemplate.UpstreamMarker, proxyTarget, StringComparison.Ordinal)
            .Replace(NginxTemplate.DistMarker, ToNginxPath(distRoot), StringComparison.Ordinal);
    }

    public void CheckPrerequisites(string deploymentRoot, ApiProxyPathMode apiPathMode, DeploymentPorts ports)
    {
        _ = Generate(deploymentRoot, apiPathMode, ports);
        _ = ResolveBundleFiles();
    }

    // 仅对前端暂存成功后的同一批次执行。调用方应确保批次和交付包目录可信且不可由低权限用户写入。
    public async Task<CheckedNginxConfiguration> PrepareAndCheckAsync(string deploymentRoot, string stagedDist, ApiProxyPathMode apiPathMode, DeploymentPorts ports)
    {
        var root = LocalPath.Normalize(deploymentRoot);
        var config = Generate(root, apiPathMode, ports);
        var dist = LocalPath.Normalize(stagedDist);
        var relative = Path.GetRelativePath(DeploymentLayout.StagingRoot(root), dist).Split(Path.DirectorySeparatorChar);
        if (relative.Length != 2 || !Guid.TryParseExact(relative[0], "N", out _) ||
            !string.Equals(relative[1], "dist", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Nginx 校验必须使用本次部署生成的前端暂存目录。", nameof(stagedDist));

        LocalPath.RequireOrdinaryDirectoryChain(dist);
        LocalPath.RequireOrdinaryFile(Path.Combine(dist, "index.html"));
        var (executable, sourceMimeTypes) = ResolveBundleFiles();

        var checkPrefix = Path.Combine(Path.GetDirectoryName(dist)!, "nginx-check");
        if (File.Exists(checkPrefix) || Directory.Exists(checkPrefix))
            throw new IOException("该批次已有 Nginx 校验目录，拒绝覆盖，请使用新的暂存批次。");

        LocalPath.CreateOrdinaryDirectory(checkPrefix);
        LocalPath.CreateOrdinaryDirectory(Path.Combine(checkPrefix, "logs"));
        LocalPath.CreateOrdinaryDirectory(Path.Combine(checkPrefix, "run"));
        // Windows 版 Nginx 会创建 temp/client_body_temp 等子目录，但要求 temp 父目录已存在。
        LocalPath.CreateOrdinaryDirectory(Path.Combine(checkPrefix, "temp"));
        var configDirectory = LocalPath.CreateOrdinaryDirectory(Path.Combine(checkPrefix, "nginx"));
        configDirectory = LocalPath.CreateOrdinaryDirectory(Path.Combine(configDirectory, "conf"));
        // 与正式启动使用同一相对布局；校验时仅替换 -p 指向的目录。
        var configPath = Path.GetFullPath(DeploymentLayout.NginxConfigRelativePath, checkPrefix);
        var mimeTypesPath = Path.Combine(configDirectory, "mime.types");
        File.Copy(sourceMimeTypes, mimeTypesPath, overwrite: false);
        using (var stream = new FileStream(configPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            writer.Write(config);

        var diagnostics = await RunSyntaxCheckAsync(executable, checkPrefix, configPath).ConfigureAwait(false);
        return new CheckedNginxConfiguration(configPath, mimeTypesPath, checkPrefix, diagnostics);
    }

    private static async Task<string> RunSyntaxCheckAsync(string executable, string checkPrefix, string configPath)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = checkPrefix,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // -t 会打开配置引用的文件；让相对日志和 PID 都落在本批次，不接触正式运行目录。
        startInfo.ArgumentList.Add("-t");
        foreach (var argument in DeploymentLayout.NginxArguments(checkPrefix, configPath))
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new IOException("无法启动随包 Nginx 配置校验进程。");
        using var deadline = new CancellationTokenSource(CheckTimeout);
        var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            var output = await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            var diagnostics = string.Join(Environment.NewLine, output.Select(line => line.Trim()).Where(line => line.Length > 0));
            if (process.ExitCode != 0)
                throw new IOException($"Nginx 配置校验失败（退出码 {process.ExitCode}），现场：{checkPrefix}{Environment.NewLine}{diagnostics}");

            return diagnostics;
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            var message = $"Nginx 配置校验超过 {CheckTimeout.TotalSeconds:0} 秒，现场：{checkPrefix}";
            if (!process.HasExited)
            {
                try
                {
                    // 仅停止本方法直接启动的校验进程，不搜索或结束其他 Nginx 实例。
                    process.Kill();
                }
                catch (InvalidOperationException race) when (process.HasExited)
                {
                    throw new TimeoutException(message, race);
                }
                catch (Win32Exception stopError)
                {
                    throw new TimeoutException($"{message}。无法结束本次校验进程（PID {process.Id}）。", stopError);
                }
            }

            throw new TimeoutException(message, ex);
        }
    }

    private (string Executable, string MimeTypes) ResolveBundleFiles()
    {
        var bundle = LocalPath.Normalize(packageRoot);
        var executable = DeploymentLayout.NginxExecutable(bundle);
        var mimeTypes = DeploymentLayout.NginxMimeTypes(bundle);
        LocalPath.RequireOrdinaryFile(executable);
        LocalPath.RequireOrdinaryFile(mimeTypes);
        return (executable, mimeTypes);
    }

    private static string ToNginxPath(string path) => path.Replace('\\', '/');
}
