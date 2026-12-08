using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using yuchenDt.Deploy;

// 测试不读取用户的配置，不接受部署路径参数，也不删除测试现场。
var sandbox = Directory.CreateTempSubdirectory("yuchenDt-file-switch-").FullName;
Console.WriteLine($"测试目录：{sandbox}");

var managed = Directory.CreateDirectory(Path.Combine(sandbox, "managed")).FullName;
WriteNew(Path.Combine(managed, "backend", "application-local.yml"), "现有外部配置");
WriteNew(NginxExtraConfig(managed), "未受管的 Nginx 配置");

var first = DeploymentFileSwitch.Apply(managed, Prepare(managed, "v1"));
Require(first.PreviousFilesPath is null && File.Exists(first.JournalPath), "首次切换不应有旧文件备份，且要归档记录。");
CheckActive(managed, "v1");
Console.WriteLine("[通过] 首次切换并保留外部配置");

var second = DeploymentFileSwitch.Apply(managed, Prepare(managed, "v2"));
Require(second.PreviousFilesPath is { } backup &&
    File.ReadAllText(Path.Combine(backup, "backend.jar")) == "v1" &&
    File.ReadAllText(Path.Combine(backup, "dist", "index.html")) == "v1" &&
    File.ReadAllText(Path.Combine(backup, "nginx.conf")) == "v1" &&
    File.ReadAllText(Path.Combine(backup, "mime.types")) == "v1", "重复切换必须保留上一版的四项制品。");
CheckActive(managed, "v2");
Console.WriteLine("[通过] 重复切换并备份上一版");

var failing = Prepare(managed, "v3");
var failingRoot = AttemptRoot(managed, failing);
var locked = Path.Combine(failingRoot, "nginx-check", "nginx", "conf", "mime.types");
// Windows 下拒绝共享删除，令最后一项新文件无法改名，验证前面完成的步骤确实能回退。
using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
    ExpectRefusal(() => DeploymentFileSwitch.Apply(managed, failing), "已恢复切换前的受管目标");
CheckActive(managed, "v2");
Require(File.ReadAllText(Path.Combine(failingRoot, "backend", "yuchenDt.jar")) == "v3" &&
    File.ReadAllText(Path.Combine(failingRoot, "dist", "index.html")) == "v3" &&
    File.Exists(Path.Combine(failingRoot, "switch.journal")) &&
    !File.Exists(Path.Combine(DeploymentLayout.ManagedRoot(managed), "switch.pending")), "回退后应保留新制品和归档记录，且解除中断阻塞。");
Console.WriteLine("[通过] 文件占用导致切换失败，已恢复旧版");

var launchFailure = Prepare(managed, "v4");
ExpectRefusal(() => DeploymentFileSwitch.Apply(managed, launchFailure, () =>
{
    CheckActive(managed, "v4");
    throw new IOException("模拟启动失败，本批进程已停止。");
}), "已恢复切换前的受管目标");
CheckActive(managed, "v2");
Console.WriteLine("[通过] 文件已切换但启动失败，确认无本批进程时恢复旧版");

var needsReview = Directory.CreateDirectory(Path.Combine(sandbox, "needs-review")).FullName;
var uncertain = Prepare(needsReview, "candidate");
ExpectRefusal(() => DeploymentFileSwitch.Apply(needsReview, uncertain,
    () => throw new DeploymentRecoveryRequiredException("模拟进程身份未知，不允许回退。")), "不允许回退");
Require(File.ReadAllText(Path.Combine(needsReview, "dist", "index.html")) == "candidate" &&
    File.Exists(Path.Combine(DeploymentLayout.ManagedRoot(needsReview), "switch.pending")) &&
    !File.Exists(Path.Combine(AttemptRoot(needsReview, uncertain), "switch.journal")), "进程不确定时必须保留已切换的文件和中断记录。");
Console.WriteLine("[通过] 无法确认进程状态时不移动正在使用的文件");

var unmanaged = Directory.CreateDirectory(Path.Combine(sandbox, "unmanaged")).FullName;
var unmanagedIndex = Path.Combine(unmanaged, "dist", "index.html");
WriteNew(unmanagedIndex, "现场已有前端");
var unmanagedAttempt = Prepare(unmanaged, "candidate");
ExpectRefusal(() => DeploymentFileSwitch.Apply(unmanaged, unmanagedAttempt), "未登记");
Require(File.ReadAllText(unmanagedIndex) == "现场已有前端", "未受管前端不能被覆盖。");
Console.WriteLine("[通过] 拒绝覆盖未登记的文件");

var pending = Path.Combine(DeploymentLayout.ManagedRoot(managed), "switch.pending");
WriteNew(pending, "模拟异常中断记录");
var pendingAttempt = Prepare(managed, "after-interruption");
ExpectRefusal(() => DeploymentFileSwitch.Apply(managed, pendingAttempt), "未完成的文件切换记录");
CheckActive(managed, "v2");
Require(File.ReadAllText(pending) == "模拟异常中断记录", "不能自动清理中断记录。");
Console.WriteLine("[通过] 有上次中断记录时阻止继续切换");

CheckFrontendBinding(Path.Combine(sandbox, "frontend-binding"));
CheckStalePidRecovery(Path.Combine(sandbox, "stale-pid"));

static void CheckStalePidRecovery(string root)
{
    var switched = Prepare(root, "已部署");
    DeploymentFileSwitch.Apply(root, switched, () => { }); // 只写入已完成记录，不启动服务。
    var noLaunch = Prepare(root, "无启动记录");
    ExpectRefusal(() => DeploymentFileSwitch.Apply(root, noLaunch, () => throw new IOException("模拟启动失败")), "已恢复");

    var preflight = new PreflightChecks(root);
    var deployment = new DeploymentCoordinator(preflight, new StagingValidation(new NginxConfiguration(root)), new DeploymentServices(root));
    var store = new DeploymentRunStateStore(root);
    var pidPath = DeploymentLayout.NginxPidFile(root);
    var currentPid = checked((uint)Environment.ProcessId);
    var nginx = new StartedService(ServiceKind.Nginx, new ProcessIdentity(currentPid, 1, DeploymentLayout.NginxExecutable(root)), "");
    // 一个 PID 不存在，另一个已被较新进程复用。旧 Nginx 的文件内容仍与旧记录匹配。
    var backend = new StartedService(ServiceKind.Backend, new ProcessIdentity(0x7fff_fffc, 1, Path.Combine(root, "java.exe")), "");
    var occupied = WindowsTcpListeners.Read().Select(entry => entry.Endpoint.Port).ToHashSet();
    var freePorts = Enumerable.Range(48500, 1000).Where(port => !occupied.Contains(port)).Take(2).ToArray();
    Require(freePorts.Length == 2, "测试需要两个当前无监听的端口。");
    var state = new DeploymentRunState(root, switched, null, backend, nginx, freePorts[0], freePorts[1]);
    var pidText = currentPid.ToString(CultureInfo.InvariantCulture) + "\r\n";
    WriteNew(pidPath, pidText);
    store.Save(state);

    var view = deployment.Inspect(root);
    var recoverable = view.RecoverablePid ?? throw new InvalidOperationException("完整且已退出的部署应允许归档相符的 PID。");
    Require(!view.MustKeepRoot && !view.CanStop && !view.CanOpen && File.ReadAllText(pidPath) == pidText,
        "恢复候选应允许开启服务，且只读检查必须保留 PID 文件。");
    var settings = new DeploymentSettings
    {
        DeploymentRoot = root,
        BackendPort = state.BackendPort,
        FrontendBinding = new NginxListenBinding(state.FrontendAddress, state.FrontendPort)
    };
    var progress = new Progress<string>();
    ExpectRefusal(() => deployment.Deploy(settings, ApiProxyPathMode.PreservePrefix, progress, null), "重新确认开启服务");
    ExpectRefusal(() => deployment.Deploy(settings, ApiProxyPathMode.PreservePrefix, progress,
        recoverable with { AttemptId = Guid.NewGuid() }), "重新确认开启服务");
    ExpectRefusal(() => deployment.Deploy(settings, ApiProxyPathMode.PreservePrefix, progress, recoverable), "部署预检未通过");
    Require(File.ReadAllText(pidPath) == pidText && store.Load() == state, "未确认或预检失败时不得归档 PID。");
    Console.WriteLine("[通过] 确认同一批次后才允许恢复，预检失败保留原现场");

    store.Save(state with { AttemptId = noLaunch });
    RequireBlocked("归档记录未确认受管进程成功启动");
    // 用当前测试进程的真实身份核对存活分支。无论文件可否用于停止，都不能恢复。
    using (var self = System.Diagnostics.Process.GetCurrentProcess())
    {
        var live = new ProcessIdentity(currentPid, self.StartTime.ToFileTimeUtc(), Environment.ProcessPath!);
        store.Save(state with { Nginx = nginx with { Identity = live } });
        view = deployment.Inspect(root);
        Require(view.NginxRunning && view.MustKeepRoot && view.RecoverablePid is null, "受管进程还在运行时不能归档 PID。");
        store.Save(state with { Nginx = nginx with { Identity = live with { ExecutablePath = nginx.Identity.ExecutablePath } } });
        ExpectRefusal(() => deployment.Inspect(root), "启动时间或程序路径不符");
    }
    store.Save(state with { Nginx = null });
    RequireBlocked("无法对应到已核验的实例");
    store.Save(state);
    File.WriteAllText(pidPath, "1");
    RequireBlocked("PID 文件与上次记录的主进程不符");
    ExpectRefusal(() => DeploymentServices.ArchiveStaleNginxPid(root, recoverable.NginxIdentity), "PID 文件与上次记录的主进程不符");
    File.WriteAllText(pidPath, pidText);

    using (var listener = new TcpListener(IPAddress.Loopback, 0))
    {
        listener.Start();
        var occupiedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        store.Save(state with { FrontendPort = occupiedPort, BackendPort = freePorts.First(port => port != occupiedPort) });
        RequireBlocked("已被监听");
    }
    store.Save(state);
    var archive = DeploymentServices.ArchiveStaleNginxPid(root, recoverable.NginxIdentity);
    Require(!File.Exists(pidPath) && File.ReadAllText(archive) == pidText && store.Load() == state &&
        !deployment.Inspect(root).MustKeepRoot, "原样保留 PID 备份，且归档后再次打开时仍应允许开启服务。");
    Console.WriteLine("[通过] 拒绝身份不符和端口占用，归档后保留原运行记录并解除锁定");

    WriteNew(pidPath, pidText);
    // 未完成启动或切换时保持严格身份校验，模拟原 PID 已退出且没有复用。
    var interruptedNginx = nginx with { Identity = nginx.Identity with { Pid = 0x7fff_fff8 } };
    store.Save(state with { Starting = ServiceKind.Nginx, Nginx = interruptedNginx });
    RequireBlocked("未完成的启动记录");
    store.Save(state with { Nginx = interruptedNginx });
    WriteNew(Path.Combine(DeploymentLayout.ManagedRoot(root), "switch.pending"), "模拟异常中断");
    RequireBlocked("未完成的文件切换记录");
    Require(File.ReadAllText(pidPath) == pidText, "有未完成记录时保留原 PID 文件。");
    Console.WriteLine("[通过] 启动或切换被中断时继续拦截并保留现场");

    void RequireBlocked(string reason)
    {
        var blocked = deployment.Inspect(root);
        Require(blocked.MustKeepRoot && blocked.RecoverablePid is null && blocked.ReviewReason?.Contains(reason, StringComparison.Ordinal) == true,
            $"应保留锁定原因：{reason}。实际：{blocked.ReviewReason}");
    }
}

static void CheckFrontendBinding(string root)
{
    var template = new NginxTemplate(root);
    const string sample = """
        http {
            server {
                # 示例：; listen 0.0.0.0:8858; }
                listen 127.0.0.1:8858;
                add_header X-Example "listen 0.0.0.0:8858; }";
                root "@@DEPLOY_DIST@@";
                location /api/ {
                    proxy_pass @@DEPLOY_UPSTREAM@@;
                }
            }
        }
        """;
    const string loopbackLine = "listen 127.0.0.1:8858;";
    const string lanLine = "listen 192.168.1.4:8858;";
    WriteNew(template.FilePath, sample);
    var loopback = template.ReadBinding();
    Require(loopback == new NginxListenBinding("127.0.0.1", 8858), "原回环监听应继续支持，注释和引号内容不算指令。");
    var lanText = sample.Replace(loopbackLine, lanLine, StringComparison.Ordinal);
    File.WriteAllText(template.FilePath, lanText);
    var lan = template.ReadBinding();
    Require(lan == new NginxListenBinding("192.168.1.4", 8858), "应继续支持单条内网监听。");
    ExpectRefusal(() => template.ReadForDeployment(loopback), "监听已变为");
    ExpectRefusal(() => template.SavePort(loopback, 8860), "监听已变为");
    var lanEdit = template.SavePort(lan, 8860);
    Require(lanEdit == (lan with { Port = 8860 }) && template.ReadBinding() == lanEdit &&
        File.ReadAllText(template.FilePath) == lanText.Replace(lanLine, "listen 192.168.1.4:8860;", StringComparison.Ordinal),
        "界面保存单监听端口时不能改写模板其它内容。");

    const string rootLine = "root \"@@DEPLOY_DIST@@\";";
    var dualText = lanText.Replace(rootLine, $"{rootLine}\n        {loopbackLine}", StringComparison.Ordinal);
    File.WriteAllText(template.FilePath, dualText);
    var dual = template.ReadBinding();
    Require(dual == (lan with { AlsoLoopback = true }), "同一 server 内的两条监听不必相邻；双监听以内网地址为主。");
    ExpectRefusal(() => template.ReadForDeployment(lan), "监听已变为");
    ExpectRefusal(() => template.SavePort(lan, 8860), "监听已变为");
    File.WriteAllText(template.FilePath, sample.Replace(loopbackLine, $"{loopbackLine}\n        {lanLine}", StringComparison.Ordinal));
    Require(template.ReadBinding() == dual, "调换监听声明顺序不应改变访问地址。");
    File.WriteAllText(template.FilePath, dualText);

    var settings = new DeploymentSettings { FrontendBinding = dual, BackendPort = 8183 };
    var ports = settings.RequirePorts();
    var config = new NginxConfiguration(root).Generate(root, ApiProxyPathMode.PreservePrefix, ports);
    Require(config.Contains(lanLine, StringComparison.Ordinal) && config.Contains(loopbackLine, StringComparison.Ordinal) &&
        config.Contains("proxy_pass http://127.0.0.1:8183;", StringComparison.Ordinal) &&
        ports.AccessUrl == "http://192.168.1.4:8858" && ports.LoopbackAccessUrl == "http://127.0.0.1:8858",
        "生成配置须保留两条监听，主访问地址使用内网地址，后端继续回环转发。");
    var edited = template.SavePort(dual, 18858);
    var expected = dualText.Replace(lanLine, "listen 192.168.1.4:18858;", StringComparison.Ordinal)
        .Replace(loopbackLine, "listen 127.0.0.1:18858;", StringComparison.Ordinal);
    Require(edited == (dual with { Port = 18858 }) && template.ReadBinding() == edited && File.ReadAllText(template.FilePath) == expected,
        "界面保存双监听端口时只应同步改两个端口，即使端口位数发生变化。");

    foreach (var invalid in new[] { "0.0.0.0:8858", "*:8858", "localhost:8858", "[::1]:8858", "192.168.1:8858", "224.0.0.1:8858", "192.168.1.4:65536" })
    {
        File.WriteAllText(template.FilePath, sample.Replace("127.0.0.1:8858", invalid, StringComparison.Ordinal));
        ExpectRefusal(() => template.ReadBinding(), "具体的 IPv4 地址");
    }
    var invalidPairs = new (string Text, string Reason)[]
    {
        (dualText.Replace(lanLine, "listen 192.168.1.4:8860;", StringComparison.Ordinal), "相同端口"),
        (sample.Replace("http {", $"http {{\n    server {{ {lanLine} }}", StringComparison.Ordinal), "同一个 server 块"),
        (dualText.Replace(lanLine, $"{lanLine} listen 192.168.1.5:8858;", StringComparison.Ordinal), "一条或两条"),
        (dualText.Replace(lanLine, loopbackLine, StringComparison.Ordinal), "非回环的本机 IPv4"),
        (dualText.Replace(loopbackLine, "listen 192.168.1.5:8858;", StringComparison.Ordinal), "非回环的本机 IPv4")
    };
    foreach (var (invalidText, reason) in invalidPairs)
    {
        File.WriteAllText(template.FilePath, invalidText);
        ExpectRefusal(() => template.ReadBinding(), reason);
    }
    Console.WriteLine("[通过] 兼容单监听；双监听只接受同一 server 块内的回环和内网 IPv4 同端口配置");

    var settingsStore = new DeploymentSettingsStore(root);
    WriteNew(settingsStore.FilePath, """{"frontendPort":7777,"backendPort":8183}""");
    var loadedSettings = settingsStore.Load();
    Require(loadedSettings.LegacyFrontendPort == 0 && loadedSettings.FrontendBinding is null && loadedSettings.BackendPort == 8183,
        "读取旧配置时不得使用旧前端端口。");
    settingsStore.Save(settings);
    using var savedConfig = JsonDocument.Parse(File.ReadAllText(settingsStore.FilePath));
    Require(!savedConfig.RootElement.TryGetProperty("frontendPort", out _) &&
        !savedConfig.RootElement.TryGetProperty("frontendBinding", out _), "前端监听不应写到 config.json。");

    var runStore = new DeploymentRunStateStore(root);
    var legacyState = new DeploymentRunState(root, Guid.NewGuid(), null, null, null, lan.Port, ports.Backend);
    var statePath = Path.Combine(DeploymentLayout.ManagedRoot(root), "run", "services.json");
    WriteNew(statePath, JsonSerializer.Serialize(new
    {
        legacyState.Root, legacyState.AttemptId, legacyState.Starting, legacyState.Backend, legacyState.Nginx,
        legacyState.FrontendPort, legacyState.BackendPort
    }));
    Require(runStore.Load() == legacyState && legacyState.FrontendAddress == "127.0.0.1", "旧记录没有地址时应兼容原回环默认值。");
    var lanState = legacyState with { FrontendAddress = lan.Address };
    File.WriteAllText(statePath, JsonSerializer.Serialize(new
    {
        lanState.Root, lanState.AttemptId, lanState.Starting, lanState.Backend, lanState.Nginx,
        lanState.FrontendPort, lanState.BackendPort, lanState.FrontendAddress
    }));
    Require(runStore.Load() == lanState && !lanState.FrontendAlsoLoopback, "旧版单内网地址记录不得误显示回环访问。");
    var dualState = lanState with { FrontendAlsoLoopback = true };
    runStore.Save(dualState);
    Require(runStore.Load() == dualState, "双监听运行记录应保留两个访问地址，不受后续模板修改影响。");
    Console.WriteLine("[通过] config.json 不保存前端监听，运行记录兼容旧版并保留实际单监听或双监听方式");
}

static Guid Prepare(string root, string version)
{
    var id = Guid.NewGuid();
    var attempt = AttemptRoot(root, id);
    WriteNew(Path.Combine(attempt, "backend", "yuchenDt.jar"), version);
    WriteNew(Path.Combine(attempt, "dist", "index.html"), version);
    var config = Path.Combine(attempt, "nginx-check", "nginx", "conf");
    WriteNew(Path.Combine(config, "nginx.conf"), version);
    WriteNew(Path.Combine(config, "mime.types"), version);
    return id;
}

static string AttemptRoot(string root, Guid id) => Path.Combine(DeploymentLayout.StagingRoot(root), id.ToString("N"));

static string NginxExtraConfig(string root) => Path.Combine(DeploymentLayout.ManagedRoot(root), "nginx", "conf", "custom.conf");

static void CheckActive(string root, string version)
{
    var nginx = Path.Combine(DeploymentLayout.ManagedRoot(root), "nginx", "conf");
    foreach (var path in new[] { Path.Combine(root, "backend", "yuchenDt.jar"), Path.Combine(root, "dist", "index.html"),
        Path.Combine(nginx, "nginx.conf"), Path.Combine(nginx, "mime.types") })
        Require(File.ReadAllText(path) == version, $"制品版本应为 {version}：{path}");
    Require(File.ReadAllText(Path.Combine(root, "backend", "application-local.yml")) == "现有外部配置", "不能覆盖业务配置。");
    Require(File.ReadAllText(NginxExtraConfig(root)) == "未受管的 Nginx 配置", "不能覆盖其他 Nginx 配置。");
}

static void WriteNew(string path, string value)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    using var writer = new StreamWriter(stream);
    writer.Write(value);
}

static void ExpectRefusal(Action action, string reason)
{
    try
    {
        action();
    }
    catch (IOException ex) when (ex.Message.Contains(reason, StringComparison.Ordinal))
    {
        return;
    }
    throw new InvalidOperationException($"应拒绝操作：{reason}");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
