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
    throw new InvalidOperationException($"应拒绝切换：{reason}");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
