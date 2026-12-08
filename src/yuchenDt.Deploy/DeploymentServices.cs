using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace yuchenDt.Deploy;

internal enum ServiceKind { Backend, Nginx }

internal sealed record StartedService(ServiceKind Kind, ProcessIdentity Identity, string LogPath);

internal sealed record StaleNginxPid(Guid AttemptId, ProcessIdentity NginxIdentity);

// 仅供部署编排持有操作权限时调用：部署目录、交付包和 JDK 须来自可信来源，且只能由可信运维写入。
internal sealed class DeploymentServices(string packageRoot)
{
    private const uint StopTimeoutMs = 15000;

    public StartedService StartBackend(string deploymentRoot, string verifiedJavaExecutable)
    {
        var java = LocalPath.Normalize(verifiedJavaExecutable);
        if (!string.Equals(Path.GetFileName(java), "java.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("启动后端需要使用已检测的 JDK java.exe 路径。", nameof(verifiedJavaExecutable));
        LocalPath.RequireOrdinaryFile(java);

        var root = LocalPath.Normalize(deploymentRoot);
        var jar = Path.Combine(root, "backend", "yuchenDt.jar");
        LocalPath.RequireOrdinaryFile(jar);
        var logs = PrepareLogs(root);
        return StartManaged(ServiceKind.Backend, java, Path.GetDirectoryName(jar)!, ["-jar", jar], NewLog(logs, "backend"));
    }

    public StartedService StartNginx(string deploymentRoot)
    {
        var root = LocalPath.Normalize(deploymentRoot);
        var (prefix, config, executable) = ResolveNginx(root);
        var logs = PrepareLogs(root);
        LocalPath.CreateOrdinaryDirectory(Path.Combine(prefix, "run"));
        LocalPath.CreateOrdinaryDirectory(Path.Combine(prefix, "temp"));
        RequireNoNginxPid(root);

        return StartManaged(ServiceKind.Nginx, executable, prefix, DeploymentLayout.NginxArguments(prefix, config), NewLog(logs, "nginx-start"));
    }

    public static void ConfirmNginxStarted(string deploymentRoot, StartedService nginx)
    {
        RequireKind(nginx, ServiceKind.Nginx);
        var pidFile = DeploymentLayout.NginxPidFile(deploymentRoot);
        using var master = WindowsChildProcess.OpenVerified(nginx.Identity)
            ?? throw new IOException($"Nginx 进程已退出。日志：{nginx.LogPath}");
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (master.WaitForExit(0))
                throw new IOException($"Nginx 启动后退出（退出码 {master.ExitCode}）。日志：{nginx.LogPath}");
            if (TryReadNginxPid(pidFile) is { } pid)
            {
                if (pid == master.Pid)
                    return;
                throw new IOException($"Nginx 主进程与本批次 PID 文件不符：{pidFile}");
            }
            Thread.Sleep(50);
        }
        throw new TimeoutException($"未确认 Nginx 主进程已写入 PID。日志：{nginx.LogPath}");
    }

    public static void RequireNoNginxPid(string deploymentRoot) => RequireNoPidFile(DeploymentLayout.NginxPidFile(deploymentRoot));

    public static bool IsRunning(StartedService service, bool treatReusedPidAsExited = false) =>
        WindowsChildProcess.IsStillRunning(service.Identity, treatReusedPidAsExited);

    public static ProcessListenerState InspectBackendListener(ProcessIdentity identity, int port)
    {
        if (!string.Equals(Path.GetFileName(identity.ExecutablePath), "java.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("后端进程记录不是 java.exe，无法核对监听状态。");
        return WindowsTcpListeners.InspectProcess(identity, port);
    }

    public static void RequireNginxWorkersExited(StartedService nginx)
    {
        RequireKind(nginx, ServiceKind.Nginx);
        var executable = nginx.Identity.ExecutablePath;
        if (!string.Equals(Path.GetFileName(executable), "nginx.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("上次运行记录的 Nginx 程序名无效，不能确认已退出。");
        // 主进程已退出并不保证工作进程已退出；同一程序路径仍在使用时不能归档 PID 或切换文件。
        var candidates = Process.GetProcessesByName("nginx");
        try
        {
            foreach (var candidate in candidates)
            {
                if (WindowsChildProcess.IsRunningExecutable((uint)candidate.Id, executable))
                    throw new IOException($"仍有进程使用上次的 Nginx 程序（PID {candidate.Id}），不能确认服务已退出。");
            }
        }
        finally
        {
            foreach (var candidate in candidates)
                candidate.Dispose();
        }
    }

    public static void RequireRecordedNginxPid(string root, ProcessIdentity identity)
    {
        var path = DeploymentLayout.NginxPidFile(root);
        if (ReadNginxPid(path) != identity.Pid)
            throw new IOException($"Nginx PID 文件与上次记录的主进程不符：{path}");
    }

    // 调用方须持有部署操作互斥，并已复核完成记录、进程状态与用户确认。只移动 PID 文件，不改运行记录。
    public static string ArchiveStaleNginxPid(string root, ProcessIdentity identity)
    {
        RequireRecordedNginxPid(root, identity);
        var path = DeploymentLayout.NginxPidFile(root);
        var archive = $"{path}.stale-{Guid.NewGuid():N}";
        File.Move(path, archive);
        return archive;
    }

    // 界面只读检查停止所需的记录和文件；真正停止时仍会重新核验进程句柄与 PID 文件。
    public void RequireStopTargets(string root, StartedService? backend, StartedService? runningNginx)
    {
        if (runningNginx is not null)
            _ = ResolveNginxStopTarget(root, runningNginx);
        if (backend is not null)
            RequireBackendStopTarget(backend);
    }

    // 编排层应先停 Nginx，确认退出后再调用 StopBackend。任一步身份核对失败时，不继续停止其他进程。
    public string? StopNginx(string deploymentRoot, StartedService nginx)
    {
        RequireKind(nginx, ServiceKind.Nginx);
        var root = LocalPath.Normalize(deploymentRoot);
        var pidFile = DeploymentLayout.NginxPidFile(root);
        using var master = WindowsChildProcess.OpenVerified(nginx.Identity);
        if (master is null)
        {
            // 只有主进程不存在且没有 PID 文件时，才认为可继续停止后端或回退文件。
            RequireNoPidFile(pidFile);
            return null;
        }

        // 持有已核对的主进程句柄，且只使用本实例的 -p / -c；PID 文件不匹配时绝不发信号。
        var (prefix, config, executable) = ResolveNginxStopTarget(root, nginx);
        var arguments = DeploymentLayout.NginxArguments(prefix, config).Concat(["-s", "quit"]).ToArray();
        var log = NewLog(PrepareLogs(root), "nginx-stop");
        using var signal = WindowsChildProcess.Start(executable, prefix, arguments, log);
        if (!signal.WaitForExit(StopTimeoutMs))
        {
            // 超时仅结束本次信号进程，不强杀 Nginx 主进程或工作进程。
            signal.Terminate(StopTimeoutMs);
            throw new TimeoutException($"Nginx 退出命令超时，未确认主进程退出。日志：{log}");
        }
        if (signal.ExitCode != 0)
            throw new IOException($"Nginx 退出命令失败（退出码 {signal.ExitCode}）。日志：{log}");
        if (!master.WaitForExit(StopTimeoutMs))
            throw new TimeoutException($"Nginx 未在等待时间内退出，未强制终止。日志：{log}");
        RequireNoPidFile(pidFile);
        return log;
    }

    public static void StopBackend(StartedService backend)
    {
        RequireBackendStopTarget(backend);
        using var process = WindowsChildProcess.OpenVerified(backend.Identity, allowTerminate: true);
        process?.Terminate(StopTimeoutMs);
    }

    private static void RequireBackendStopTarget(StartedService backend)
    {
        RequireKind(backend, ServiceKind.Backend);
        if (!string.Equals(Path.GetFileName(backend.Identity.ExecutablePath), "java.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("后端进程记录不是 java.exe，拒绝停止。");
    }

    private (string Prefix, string Config, string Executable) ResolveNginxStopTarget(string root, StartedService nginx)
    {
        RequireKind(nginx, ServiceKind.Nginx);
        var target = ResolveNginx(root);
        if (!string.Equals(target.Executable, nginx.Identity.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("当前随包 Nginx 与已记录的主进程路径不符，未发送退出命令。");
        RequireRecordedNginxPid(root, nginx.Identity);
        return target;
    }

    private static StartedService StartManaged(ServiceKind kind, string executable, string workingDirectory,
        IReadOnlyList<string> arguments, string log)
    {
        using var process = WindowsChildProcess.Start(executable, workingDirectory, arguments, log);
        try
        {
            if (process.WaitForExit(0))
                throw new IOException($"{kind} 启动后立即退出（退出码 {process.ExitCode}）。日志：{log}");

            // 返回启动证据供编排保存。无法核对时不得报作未启动或回退可能正被使用的文件。
            return new StartedService(kind, process.ReadIdentity(), log);
        }
        catch (Win32Exception ex)
        {
            throw new DeploymentRecoveryRequiredException($"已创建 {kind} 进程（PID {process.Pid}），但无法核对身份。请核对现场，不要覆盖文件。日志：{log}", ex);
        }
    }

    private (string Prefix, string Config, string Executable) ResolveNginx(string root)
    {
        var prefix = DeploymentLayout.ManagedRoot(root);
        var config = Path.GetFullPath(DeploymentLayout.NginxConfigRelativePath, prefix);
        var executable = DeploymentLayout.NginxExecutable(LocalPath.Normalize(packageRoot));
        LocalPath.RequireOrdinaryFile(config);
        LocalPath.RequireOrdinaryFile(Path.Combine(Path.GetDirectoryName(config)!, "mime.types"));
        LocalPath.RequireOrdinaryFile(executable);
        return (prefix, config, executable);
    }

    private static string PrepareLogs(string root)
    {
        var prefix = DeploymentLayout.ManagedRoot(root);
        LocalPath.RequireOrdinaryDirectoryChain(prefix);
        return LocalPath.CreateOrdinaryDirectory(Path.Combine(prefix, "logs"));
    }

    private static string NewLog(string logs, string name) => Path.Combine(logs, $"{name}-{Guid.NewGuid():N}.log");

    private static void RequireKind(StartedService service, ServiceKind kind)
    {
        if (service.Kind != kind)
            throw new IOException("运行记录的服务类型不匹配，拒绝停止。");
    }

    private static void RequireNoPidFile(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }
        throw new IOException($"Nginx PID 文件仍存在，请核对是否有旧实例或残留记录。未覆盖：{path}");
    }

    private static uint? TryReadNginxPid(string path)
    {
        try
        {
            return ReadNginxPid(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException)
        {
            // 新进程可能还没写 PID 文件，或只创建了空文件；仅在启动阶段短暂等待。
            return null;
        }
    }

    private static uint ReadNginxPid(string path)
    {
        LocalPath.RequireOrdinaryFile(path);
        using var stream = File.OpenRead(path);
        if (stream.Length == 0)
            throw new InvalidDataException($"Nginx 尚未写入 PID：{path}");
        if (stream.Length > 64)
            throw new IOException($"Nginx PID 文件大小异常：{path}");
        using var reader = new StreamReader(stream);
        if (!uint.TryParse(reader.ReadToEnd().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == 0)
            throw new IOException($"Nginx PID 文件格式无效：{path}");
        return pid;
    }
}
