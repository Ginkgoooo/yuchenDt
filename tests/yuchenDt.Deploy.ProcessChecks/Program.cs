using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using MySql.Data.MySqlClient;
using yuchenDt.Deploy;

if (args is ["--fake-child", var gate])
{
    Console.WriteLine("before-detach");
    var deadline = Stopwatch.StartNew();
    while (deadline.Elapsed < TimeSpan.FromSeconds(25) && !File.Exists(gate))
        Thread.Sleep(25);
    if (!File.Exists(gate))
        return 42;
    Console.WriteLine("after-detach");
    Console.Error.WriteLine("stderr-after-detach");
    Thread.Sleep(15000);
    return 0;
}
if (args is ["--fake-exit"])
{
    Console.Error.WriteLine("simulated-startup-error");
    return 17;
}
if (args.Length != 0)
    throw new ArgumentException("测试不接受任意工作目录或可执行文件参数。");

// 用测试程序自身模拟子进程；只监听系统分配的回环端口，不调用 Java、Nginx，不读取真实部署目录。
var sandbox = Directory.CreateTempSubdirectory("yuchenDt-process-checks-").FullName;
Console.WriteLine($"测试目录：{sandbox}");
var host = Environment.ProcessPath ?? throw new InvalidOperationException("无法确认测试宿主路径。");
var entry = Assembly.GetExecutingAssembly().Location;
var gatePath = Path.Combine(sandbox, "continue main worker");
var otherGate = Path.Combine(sandbox, "continue other worker");
var firstLog = Path.Combine(sandbox, "first.log");
var otherLog = Path.Combine(sandbox, "other.log");

using var first = Start(firstLog, "--fake-child", gatePath);
ProcessIdentity? firstIdentity = null;
var detached = false;
try
{
    using var other = Start(otherLog, "--fake-child", otherGate);
    try
    {
        firstIdentity = first.ReadIdentity();
        WaitForText(firstLog, "before-detach");
        WaitForText(otherLog, "before-detach");
        RefuseWrongIdentity(firstIdentity with { CreationFileTime = firstIdentity.CreationFileTime + 1 });
        RefuseWrongIdentity(firstIdentity with { ExecutablePath = Path.Combine(sandbox, "other.exe") });
        Require(!first.WaitForExit(0) && !other.WaitForExit(0), "身份不符时不能停止任一进程。");
        Console.WriteLine("[通过] 错误的创建时间或程序路径不会被认可");

        using (var self = Process.GetCurrentProcess())
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var owner = new ProcessIdentity(checked((uint)self.Id), self.StartTime.ToFileTimeUtc(), host);
            Require(WindowsTcpListeners.InspectProcess(owner, port) == ProcessListenerState.Listening,
                "端口和监听进程身份相符时应确认监听。");
            Require(WindowsTcpListeners.InspectProcess(firstIdentity, port) == ProcessListenerState.NotListening,
                "端口由另一进程监听时不能判为目标已监听。");
            try
            {
                _ = WindowsTcpListeners.InspectProcess(owner with { CreationFileTime = owner.CreationFileTime - 1 }, port);
                throw new InvalidOperationException("监听者 PID 相同但创建时间不同，不能确认监听。");
            }
            catch (IOException ex) when (ex.Message.Contains("不符", StringComparison.Ordinal)) { }
            listener.Stop();
            Require(WindowsTcpListeners.InspectProcess(owner, port) == ProcessListenerState.NotListening,
                "端口关闭后不应继续判为已监听。");
        }
        Console.WriteLine("[通过] 按端口和完整进程身份确认监听，拒绝其他进程与错误创建时间");

        first.Dispose();
        detached = true;
        using (File.Open(gatePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
        WaitForText(firstLog, "after-detach");
        WaitForText(firstLog, "stderr-after-detach");
        Console.WriteLine("[通过] 关闭父进程持有的句柄后，子进程仍写入 stdout 和 stderr 日志");

        using (var reopened = WindowsChildProcess.OpenVerified(firstIdentity, allowTerminate: true)
            ?? throw new InvalidOperationException("没有找到原子进程，无法验证精准停止。"))
        {
            reopened.Terminate(5000);
            Require(reopened.WaitForExit(0), "应确认目标子进程已退出。");
        }
        Require(!other.WaitForExit(0), "另一同名测试进程不能被停止。");
        Require(WindowsTcpListeners.InspectProcess(firstIdentity, 8183) == ProcessListenerState.Exited,
            "目标进程退出后应显示已退出，不看端口是否由别人占用。");
        Console.WriteLine("[通过] 重新核对身份后只停止指定进程，且可识别进程已退出");
    }
    finally
    {
        other.Terminate(5000);
    }
}
finally
{
    if (detached && firstIdentity is not null)
    {
        using var reopened = WindowsChildProcess.OpenVerified(firstIdentity, allowTerminate: true);
        reopened?.Terminate(5000);
    }
    else
    {
        first.Terminate(5000);
    }
}

var failedLog = Path.Combine(sandbox, "failed.log");
using (var failure = Start(failedLog, "--fake-exit"))
    Require(failure.WaitForExit(5000) && failure.ExitCode == 17, "必须保留模拟启动失败的退出码。");
WaitForText(failedLog, "simulated-startup-error");
Console.WriteLine("[通过] 子进程提前退出时可取得退出码和日志");

const string samplePassword = " 测试;\"'=p@ss "; // 仅用于验证转义，不发送给任何服务。
var request = MySqlConnectionRequest.Create("127.0.0.1", "3306", "test-db", "deploy", "");
var settings = MySqlScriptRunner.CreateConnectionSettings(request, samplePassword);
using var preview = new MySqlConnection(settings.ConnectionString);
var parsed = new MySqlConnectionStringBuilder(preview.ConnectionString);
Require(parsed.Server == "127.0.0.1" && parsed.Port == 3306 && parsed.Database == "test-db" && parsed.UserID == "deploy" &&
    parsed.Password == samplePassword && !parsed.PersistSecurityInfo && !parsed.Pooling && !parsed.Logging &&
    !parsed.AllowLoadLocalInfile && !parsed.AllowPublicKeyRetrieval && parsed.SslMode == MySqlSslMode.Required,
    "驱动应保留原始密码字符和明确的目标，不开启凭据回显、池化或本地文件读取。");
try
{
    _ = MySqlConnectionRequest.Create("db.example.test", "3306", "test-db", "deploy", "");
    throw new InvalidOperationException("非回环连接缺少 CA 时应拒绝执行。");
}
catch (ArgumentException ex) when (ex.Message.Contains("CA 证书", StringComparison.Ordinal)) { }
var caPath = Path.Combine(sandbox, "test-ca.pem");
File.WriteAllBytes(caPath, []);
var remote = MySqlConnectionRequest.Create("db.example.test", "3306", "test-db", "deploy", caPath);
var secure = MySqlScriptRunner.CreateConnectionSettings(remote, samplePassword);
Require(secure.SslMode == MySqlSslMode.VerifyFull && secure.SslCa == caPath, "非回环连接须校验证书和服务端身份。");
Require(MySqlScriptRunner.ConnectionTestQuery == "SELECT 1", "连接测试只允许执行固定的只读查询。");
Console.WriteLine("[通过] MySQL 连接参数、特殊字符密码、TLS 配置和固定的只读测试语句");

var scriptPath = Path.Combine(sandbox, "增量 001.sql");
const string procedure = "CREATE PROCEDURE p() BEGIN SELECT '甲;乙'; SELECT 2; END";
const string setup = "/*!40101 SET @OLD_SQL_MODE=@@SQL_MODE */";
var scriptText = $"{setup};\r\nDELIMITER $$\r\n{procedure}$$\r\nDELIMITER ;\r\nSELECT 3;\r\n";
var scriptBytes = Encoding.UTF8.GetBytes(scriptText);
File.WriteAllBytes(scriptPath, scriptBytes);
var script = await MySqlScriptRunner.ReadScriptAsync(scriptPath);
Require(script.Path == scriptPath && script.Length == scriptBytes.Length && script.Text == scriptText, "不应在执行前改写原脚本内容。");
// 无需连接数据库，直接核对锁定版本的驱动分句行为；反射仅在测试中使用。
var parser = typeof(MySqlScript).GetMethod("BreakIntoStatements", BindingFlags.Instance | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("驱动分句 API 已变更，请重新核对 DELIMITER 兼容性。");
var parts = (System.Collections.IEnumerable)parser.Invoke(MySqlScriptRunner.CreateScript(script), [false, false])!;
var statements = parts.Cast<object>().Select(part => (string?)part.GetType().GetField("text")?.GetValue(part));
Require(statements.SequenceEqual(new[] { setup, procedure, "SELECT 3" }), "DELIMITER 须保留存储过程体，且恢复分隔符后须继续执行后续语句。");
foreach (var (fileName, bytes) in new (string, byte[])[] { ("bom.sql", [0xef, 0xbb, 0xbf, 0x2d]), ("invalid.sql", [0xff]), ("empty.sql", []) })
{
    var badScript = Path.Combine(sandbox, fileName);
    File.WriteAllBytes(badScript, bytes);
    try
    {
        _ = await MySqlScriptRunner.ReadScriptAsync(badScript);
        throw new InvalidOperationException("应拒绝不符合编码要求或没有内容的脚本。");
    }
    catch (InvalidDataException) { }
}
Console.WriteLine("[通过] MySQL 脚本保留原文，DELIMITER 正确分句，无效脚本被拒绝");
return 0;

WindowsChildProcess Start(string log, params string[] childArguments)
{
    // 既支持便携 dotnet 启动 DLL，也支持用 apphost 启动测试程序。
    var arguments = string.Equals(Path.GetFileName(host), "dotnet.exe", StringComparison.OrdinalIgnoreCase)
        ? new[] { entry }.Concat(childArguments).ToArray() : childArguments;
    return WindowsChildProcess.Start(host, sandbox, arguments, log);
}

static void RefuseWrongIdentity(ProcessIdentity wrong)
{
    try
    {
        using var unexpected = WindowsChildProcess.OpenVerified(wrong, allowTerminate: true);
    }
    catch (IOException ex) when (ex.Message.Contains("不符", StringComparison.Ordinal))
    {
        return;
    }
    throw new InvalidOperationException("应拒绝错误的进程身份。");
}

static void WaitForText(string path, string expected)
{
    var timer = Stopwatch.StartNew();
    while (timer.Elapsed < TimeSpan.FromSeconds(5))
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        if (reader.ReadToEnd().Contains(expected, StringComparison.Ordinal))
            return;
        Thread.Sleep(25);
    }
    throw new TimeoutException($"未找到日志内容 {expected}：{path}");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
