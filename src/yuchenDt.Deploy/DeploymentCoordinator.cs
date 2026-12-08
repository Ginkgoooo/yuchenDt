using System.ComponentModel;
using System.Text.Json;

namespace yuchenDt.Deploy;

internal sealed record DeploymentView(bool BackendRunning, bool NginxRunning, string? BackendLog, string? NginxLog,
    DeploymentPorts? Ports = null, string? ReviewReason = null, string? StopBlockedReason = null, StaleNginxPid? RecoverablePid = null,
    ProcessIdentity? BackendIdentity = null)
{
    public bool MustKeepRoot => BackendRunning || NginxRunning || ReviewReason is not null;
    public bool CanOpen => BackendRunning && NginxRunning && ReviewReason is null;
    public bool CanStop => (BackendRunning || NginxRunning) && StopBlockedReason is null;
}

internal sealed class DeploymentCoordinator(PreflightChecks preflight, StagingValidation staging, DeploymentServices services)
{
    // 由界面工作线程调用；持有机器级互斥期间不跨 await，避免在线程间释放 Mutex。
    public (FileSwitchResult Files, string? ArchivedPid) Deploy(DeploymentSettings settings, ApiProxyPathMode mode, IProgress<string> progress,
        StaleNginxPid? confirmedPid) => Exclusive(() =>
    {
        var ports = settings.RequirePorts();
        var root = NormalizeRoot(settings.DeploymentRoot);
        LocalPath.RequireOrdinaryDirectoryChain(root);
        RequireStopped(root, confirmedPid);
        progress.Report("执行部署预检");
        RequirePreflight(settings);
        var jar = LocalPath.Normalize(settings.BackendJar);
        if (string.Equals(jar, Path.Combine(root, "backend", "yuchenDt.jar"), StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择独立的源 JAR，不要选择部署目录里的受管副本。");
        LocalPath.RequireOrdinaryFile(jar);

        var staged = staging.RunAsync(settings, mode, progress).GetAwaiter().GetResult();
        var attempt = Path.GetDirectoryName(staged.StagedDist)!;
        var id = Guid.ParseExact(Path.GetFileName(attempt), "N");
        var backend = LocalPath.CreateOrdinaryDirectory(Path.Combine(attempt, "backend"));
        File.Copy(jar, Path.Combine(backend, "yuchenDt.jar"), overwrite: false);

        // 大包暂存期间状态可能变化；只在完成校验并在互斥内复核相同的启动批次和 PID 后归档。
        PreflightChecks.RequireLocalFrontendAddress(ports.Frontend);
        PreflightChecks.RequirePortsFree(ports);
        var (jdk, java) = JdkProbe.Find();
        if (java is null)
            throw new IOException(jdk.Detail);
        RequireStopped(root, confirmedPid);
        string? archivedPid = null;
        if (confirmedPid is not null)
        {
            progress.Report("备份上次运行残留的 Nginx PID");
            archivedPid = DeploymentServices.ArchiveStaleNginxPid(root, confirmedPid.NginxIdentity);
        }

        progress.Report("切换受管文件");
        return (DeploymentFileSwitch.Apply(root, id, () => StartServices(root, id, java, ports, progress)), archivedPid);
    });

    public void Stop(string deploymentRoot) => Exclusive(() =>
    {
        var root = NormalizeRoot(deploymentRoot);
        var store = new DeploymentRunStateStore(root);
        var state = store.Load() ?? throw new IOException("当前目录没有本工具记录的服务，未停止任何进程。");
        StopRecorded(root, store, state);
        return true;
    });

    public DeploymentView Inspect(string deploymentRoot)
    {
        if (string.IsNullOrWhiteSpace(deploymentRoot))
            return new DeploymentView(false, false, null, null);
        var root = NormalizeRoot(deploymentRoot);
        var state = new DeploymentRunStateStore(root).Load();
        var managed = DeploymentLayout.ManagedRoot(root);
        var pending = DeploymentRunStateStore.Exists(Path.Combine(managed, "switch.pending"));
        var pidExists = DeploymentRunStateStore.Exists(DeploymentLayout.NginxPidFile(root));
        var starting = state?.Starting is not null;
        var checkExited = !pending && state is { Starting: null, Backend: not null, Nginx: not null };
        var (backendRunning, nginxRunning) = InspectProcesses(state, checkExited);
        DeploymentPorts? ports = state is null ? null : new DeploymentPorts(
            new NginxListenBinding(state.FrontendAddress, state.FrontendPort, state.FrontendAlsoLoopback), state.BackendPort);
        var nginxReview = !nginxRunning && pidExists ? "Nginx PID 文件仍存在，但无法对应到已核验的实例。" : null;
        StaleNginxPid? recoverablePid = null;
        if (checkExited && !backendRunning && !nginxRunning && state?.Nginx is { } exitedNginx)
        {
            try
            {
                DeploymentServices.RequireNginxWorkersExited(exitedNginx);
                if (pidExists)
                {
                    DeploymentFileSwitch.RequireCompletedSwitch(root, state.AttemptId);
                    DeploymentServices.RequireRecordedNginxPid(root, exitedNginx.Identity);
                    PreflightChecks.RequirePortsFree(ports!.Value);
                    recoverablePid = new StaleNginxPid(state.AttemptId, exitedNginx.Identity);
                    nginxReview = null;
                }
            }
            catch (Exception ex) when (IsOperationError(ex))
            {
                nginxReview = ex.Message;
            }
        }
        const string startingReason = "存在未完成的启动记录，请核对现场。";
        var reviewReason = pending ? "存在未完成的文件切换记录，请核对现场。" : starting ? startingReason : nginxReview;
        var stopBlockedReason = starting ? startingReason : nginxReview;
        if (stopBlockedReason is null && (backendRunning || nginxRunning))
        {
            try
            {
                services.RequireStopTargets(root, state?.Backend, nginxRunning ? state?.Nginx : null);
            }
            catch (Exception ex) when (IsOperationError(ex))
            {
                stopBlockedReason = ex.Message;
            }
        }
        return new DeploymentView(backendRunning, nginxRunning, state?.Backend?.LogPath, state?.Nginx?.LogPath,
            ports, reviewReason, stopBlockedReason, recoverablePid, state?.Backend?.Identity);
    }

    private static (bool Backend, bool Nginx) InspectProcesses(DeploymentRunState? state, bool checkExited)
    {
        // 仅完整批次的两个原进程都不再存在时，才把可核实的 PID 复用判为原服务已退出。
        // 归档后如果部署失败，旧运行记录仍在；无 PID 文件时也要能按同样方式识别。
        if (checkExited && state is { Backend: { } backend, Nginx: { } nginx } &&
            !DeploymentServices.IsRunning(nginx, treatReusedPidAsExited: true) &&
            !DeploymentServices.IsRunning(backend, treatReusedPidAsExited: true))
            return (false, false);
        return (state?.Backend is { } b && DeploymentServices.IsRunning(b), state?.Nginx is { } n && DeploymentServices.IsRunning(n));
    }

    internal static bool IsOperationError(Exception ex) => ex is ArgumentException or IOException or InvalidDataException
        or UnauthorizedAccessException or NotSupportedException or Win32Exception or TimeoutException or JsonException;

    private void StartServices(string root, Guid attemptId, string java, DeploymentPorts ports, IProgress<string> progress)
    {
        var store = new DeploymentRunStateStore(root);
        var state = new DeploymentRunState(root, attemptId, null, null, null, ports.Frontend.Port, ports.Backend,
            ports.Frontend.Address, ports.Frontend.AlsoLoopback);
        try
        {
            progress.Report("启动后端 Java");
            // 先落盘启动意图，再创建进程，最后保存身份。中途崩溃不会被误判为没有进程。
            store.Save(state with { Starting = ServiceKind.Backend });
            var backend = services.StartBackend(root, java);
            state = state with { Backend = backend };
            store.Save(state);
            if (!DeploymentServices.IsRunning(backend))
                throw new IOException($"后端启动后已退出。日志：{backend.LogPath}");

            progress.Report("启动 Nginx");
            store.Save(state with { Starting = ServiceKind.Nginx });
            var nginx = services.StartNginx(root);
            state = state with { Nginx = nginx };
            store.Save(state);
            DeploymentServices.ConfirmNginxStarted(root, nginx);
            if (!DeploymentServices.IsRunning(backend))
                throw new IOException($"后端已退出。日志：{backend.LogPath}");
        }
        catch (Exception ex) when (ex is not DeploymentRecoveryRequiredException && IsOperationError(ex))
        {
            progress.Report("启动失败，先停止已核对的本批进程");
            try
            {
                StopRecorded(root, store, state);
                // 即使进程创建失败，也需要用明确的状态清除已持久化的启动意图。
                store.Save(state with { Backend = null, Nginx = null });
            }
            catch (Exception stopError) when (IsOperationError(stopError))
            {
                throw new DeploymentRecoveryRequiredException($"启动失败，且无法确认本批进程已停止或记录已保存。未回退文件。{stopError.Message}",
                    new AggregateException(ex, stopError));
            }
            throw new IOException($"启动失败，本批进程已停止或未创建。{ex.Message}", ex);
        }
    }

    private void StopRecorded(string root, DeploymentRunStateStore store, DeploymentRunState state)
    {
        if (state.Starting is not null)
            throw new IOException("存在未完成的启动记录，无法确认进程身份；请核对现场，不会强制结束进程。");
        if (state.Nginx is { } nginx)
        {
            services.StopNginx(root, nginx);
            state = state with { Nginx = null };
            store.Save(state);
        }
        else
        {
            // 没有可核对的主进程记录时，不把残留 PID 文件当作可以继续停止或回退的证据。
            DeploymentServices.RequireNoNginxPid(root);
        }
        if (state.Backend is { } backend)
        {
            DeploymentServices.StopBackend(backend);
            store.Save(state with { Backend = null });
        }
    }

    private void RequireStopped(string root, StaleNginxPid? confirmedPid)
    {
        var view = Inspect(root);
        if (view.ReviewReason is { } reason)
            throw new IOException($"运行记录需要核对，未继续切换文件：{reason}");
        if (view.MustKeepRoot)
            throw new IOException("发现受管服务正在运行，请先停止，不会继续切换文件。");
        if (view.RecoverablePid != confirmedPid)
            throw new IOException("Nginx PID 恢复状态已变化，请核对后重新确认开启服务。未改动运行记录。");
    }

    private void RequirePreflight(DeploymentSettings settings)
    {
        var failures = preflight.Run(settings).Where(item => item.Outcome == CheckOutcome.Failed).ToArray();
        if (failures.Length > 0)
            throw new IOException("部署预检未通过：" + Environment.NewLine +
                string.Join(Environment.NewLine, failures.Select(item => $"{item.Item}：{item.Detail}")));
    }

    private static string NormalizeRoot(string path) => Path.TrimEndingDirectorySeparator(LocalPath.Normalize(path));

    private static T Exclusive<T>(Func<T> operation)
    {
        using var gate = new Mutex(false, @"Global\yuchenDt.Deploy.Operations");
        var held = false;
        try
        {
            try { held = gate.WaitOne(0); }
            catch (AbandonedMutexException) { held = true; } // 持久化记录仍须独立核对。
            if (!held)
                throw new IOException("另一个部署或停止操作正在执行，请稍后重试。");
            return operation();
        }
        finally
        {
            if (held)
                gate.ReleaseMutex();
        }
    }
}
