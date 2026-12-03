using System.Diagnostics;
using System.Reflection;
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

// 用测试程序自身模拟子进程；不调用 Java、Nginx，不绑定端口，不读取真实部署目录。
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
        Console.WriteLine("[通过] 重新核对身份后只停止指定进程");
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
