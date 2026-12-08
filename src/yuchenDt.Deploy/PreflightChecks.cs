using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;

namespace yuchenDt.Deploy;

internal enum CheckOutcome { Passed, Warning, Failed }

internal sealed record CheckResult(string Item, CheckOutcome Outcome, string Detail);
internal sealed record PreflightResult(DeploymentSettings Settings, IReadOnlyList<CheckResult> Checks, BackendPortRecommendation? Recommendation);

internal sealed class PreflightChecks(string packageRoot)
{
    private readonly NginxTemplate _template = new(packageRoot);

    public IReadOnlyList<CheckResult> Run(DeploymentSettings settings) => Check(settings, fillBackendPort: false).Checks;
    public PreflightResult RunForUser(DeploymentSettings settings) => Check(settings, fillBackendPort: true);

    private PreflightResult Check(DeploymentSettings settings, bool fillBackendPort)
    {
        var jar = CheckSelectedFile("后端 JAR", settings.BackendJar, ".jar");
        var results = new List<CheckResult>
        {
            jar,
            CheckSelectedFile("前端 ZIP", settings.FrontendZip, ".zip", inspectZip: true),
            CheckDeploymentRoot(settings.DeploymentRoot),
            CheckReadableFile("随包 Nginx", DeploymentLayout.NginxExecutable(packageRoot)),
            CheckReadableFile("Nginx MIME 类型", DeploymentLayout.NginxMimeTypes(packageRoot)),
            JdkProbe.Check()
        };

        BackendPortRecommendation? recommendation = null;
        if (jar.Outcome == CheckOutcome.Passed)
        {
            var (result, suggested) = CheckJarPorts(settings.BackendJar);
            results.Add(result);
            recommendation = suggested;
        }
        if (recommendation is { } recommended)
        {
            if (fillBackendPort && settings.BackendPort is null)
            {
                settings = settings with { BackendPort = recommended.Port };
                results.Add(new CheckResult("后端实际端口", CheckOutcome.Passed, $"已填入 {recommended.Port}（{recommended.Source}），部署前请核对。"));
            }
            else if (settings.BackendPort != recommended.Port)
            {
                results.Add(new CheckResult("后端实际端口", CheckOutcome.Warning,
                    $"按 {recommended.Source} 推荐 {recommended.Port}；未覆盖已填端口，请核对实际后端配置。"));
            }
        }
        try
        {
            if (settings.FrontendBinding is not { } frontend)
                throw new IOException("请先读取有效的 Nginx 前端监听地址和端口。");
            _template.ReadForDeployment(frontend);
            RequireLocalFrontendAddress(frontend);
            results.Add(new CheckResult("Nginx 部署配置", CheckOutcome.Passed, $"监听 {frontend}。"));
        }
        catch (Exception ex) when (DeploymentCoordinator.IsOperationError(ex))
        {
            results.Add(new CheckResult("Nginx 部署配置", CheckOutcome.Failed, ex.Message));
        }
        if (settings.PortError is { } error)
            results.Add(new CheckResult("部署端口", CheckOutcome.Failed, error));
        var ports = new[] { settings.BackendPort.GetValueOrDefault(), settings.FrontendBinding?.Port ?? 0 }
            .Where(DeploymentPorts.IsValid).Distinct().ToArray();
        results.AddRange(CheckPorts(ports));
        return new PreflightResult(settings, results, recommendation);
    }

    public static void RequireLocalFrontendAddress(NginxListenBinding frontend)
    {
        if (frontend.Address == NginxListenBinding.LoopbackAddress)
            return;

        var address = IPAddress.Parse(frontend.Address);
        // 只检查本机网卡地址，不绑定端口，也不探测或改变网络配置。
        if (!NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
            adapter.GetIPProperties().UnicastAddresses.Any(entry => entry.Address.Equals(address))))
            throw new IOException($"Nginx 监听地址 {address} 未配置在本机网卡上，请检查 deploy-nginx.conf 中的 listen。");
    }

    public static void RequirePortsFree(DeploymentPorts ports)
    {
        var failures = CheckPorts(ports.Backend, ports.Frontend.Port).Where(item => item.Outcome == CheckOutcome.Failed).ToArray();
        if (failures.Length > 0)
            throw new IOException(string.Join(Environment.NewLine, failures.Select(item => $"{item.Item}：{item.Detail}")));
    }

    private static (CheckResult Result, BackendPortRecommendation? Recommendation) CheckJarPorts(string jar)
    {
        const string item = "JAR 后端端口候选";
        try
        {
            var advice = JarPortProbe.Inspect(LocalPath.Normalize(jar));
            var detail = advice.Candidates.Count > 0 ? string.Join("；", advice.Candidates) + "。" : "未读到显式的 server.port。";
            return advice.Recommendation is { } recommended
                ? (new CheckResult(item, CheckOutcome.Passed, $"{detail}推荐 {recommended.Port}（{recommended.Source}），仅供部署确认。"), recommended)
                : (new CheckResult(item, CheckOutcome.Warning, detail + advice.UncertainReason), null);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            // 看不到最终配置时不猜端口；仍允许使用运维已确认的手填端口。
            return (new CheckResult(item, CheckOutcome.Warning, "无法读取候选配置，请按目标环境确认端口。"), null);
        }
    }

    private static List<CheckResult> CheckPorts(params int[] ports)
    {
        // 这里只读取当前 TCP 监听状态，不尝试绑定端口，也不停止任何进程。
        var results = new List<CheckResult>();
        if (ports.Length == 0)
            return results;
        try
        {
            var listeners = WindowsTcpListeners.Read();
            foreach (var port in ports)
            {
                var owners = listeners.Where(listener => listener.Endpoint.Port == port).Distinct()
                    .Select(listener => $"{listener.Endpoint} → {ReadProcessName(listener.ProcessId)}（PID {listener.ProcessId}）")
                    .ToArray();
                results.Add(owners.Length == 0
                    ? new CheckResult($"TCP {port}", CheckOutcome.Passed, "当前无监听；部署时仍需复查。")
                    : new CheckResult($"TCP {port}", CheckOutcome.Failed, $"已被监听：{string.Join("；", owners)}。" +
                        "若为本工具启动的实例，请用「停止服务」；外部实例请由运维处理后重新预检。"));
            }
        }
        catch (Win32Exception ex)
        {
            results.Add(new CheckResult("TCP 端口", CheckOutcome.Failed, $"无法读取监听状态（错误码 {ex.NativeErrorCode}）。"));
        }
        catch (InvalidDataException ex)
        {
            results.Add(new CheckResult("TCP 端口", CheckOutcome.Failed, ex.Message));
        }

        return results;
    }

    private static string ReadProcessName(uint processId)
    {
        if (processId == 0 || processId > int.MaxValue)
            return "进程名称不可读";
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            // 名称仅用于定位。查不到名称时仍保留端口占用和 PID，不据此启停服务。
            return "进程名称不可读";
        }
    }

    private static CheckResult CheckSelectedFile(string item, string input, string extension, bool inspectZip = false)
    {
        if (string.IsNullOrWhiteSpace(input))
            return new CheckResult(item, CheckOutcome.Failed, "尚未选择文件。");

        try
        {
            var path = LocalPath.Normalize(input);
            if (!string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
                return new CheckResult(item, CheckOutcome.Failed, $"请选择 {extension} 文件。");

            var file = CheckReadableFile(item, path);
            if (!inspectZip || file.Outcome != CheckOutcome.Passed)
                return file;

            var (entryCount, unpackedBytes) = FrontendZip.Inspect(path);
            return new CheckResult(item, CheckOutcome.Passed,
                $"归档结构正常，根目录含 index.html。共 {entryCount} 个条目，声明解压大小 {unpackedBytes:N0} 字节；未解压内容。");
        }
        catch (InvalidDataException ex)
        {
            return new CheckResult(item, CheckOutcome.Failed, $"ZIP 校验失败：{ex.Message}");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return new CheckResult(item, CheckOutcome.Failed, ex.Message);
        }
    }

    private static CheckResult CheckDeploymentRoot(string input)
    {
        const string item = "部署目录";
        if (string.IsNullOrWhiteSpace(input))
            return new CheckResult(item, CheckOutcome.Failed, "请输入或选择部署目录。");

        try
        {
            var path = LocalPath.Normalize(input);
            var attributes = File.GetAttributes(path);
            return attributes.HasFlag(FileAttributes.Directory)
                ? new CheckResult(item, CheckOutcome.Passed, "目录存在；本次不测试写权限与可用空间。")
                : new CheckResult(item, CheckOutcome.Failed, "所选路径是文件，不是目录。");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new CheckResult(item, CheckOutcome.Warning, "目录尚不存在；本次不会创建。");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return new CheckResult(item, CheckOutcome.Failed, ex.Message);
        }
    }

    private static CheckResult CheckReadableFile(string item, string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return stream.Length > 0
                ? new CheckResult(item, CheckOutcome.Passed, "文件可读。")
                : new CheckResult(item, CheckOutcome.Failed, $"文件为空：{path}");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new CheckResult(item, CheckOutcome.Failed, $"未找到文件：{path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CheckResult(item, CheckOutcome.Failed, $"文件无法读取：{ex.Message}");
        }
    }
}
