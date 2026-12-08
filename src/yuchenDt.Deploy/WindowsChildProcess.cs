using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace yuchenDt.Deploy;

internal sealed record ProcessIdentity(uint Pid, long CreationFileTime, string ExecutablePath);

internal sealed class WindowsChildProcess : IDisposable
{
    private readonly SafeProcessHandle _handle;
    public uint Pid { get; }

    private WindowsChildProcess(uint pid, SafeProcessHandle handle)
    {
        Pid = pid;
        _handle = handle;
    }

    public static WindowsChildProcess Start(string executable, string workingDirectory, IReadOnlyList<string> arguments, string logPath)
    {
        using var output = File.OpenHandle(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Inheritable);
        var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = 1 };
        using var input = CreateFileW("NUL", 0x80000000, 3, ref security, 3, 0, 0);
        if (input.IsInvalid)
            throw LastError("无法打开子进程的 NUL 输入句柄。");

        nuint size = 0;
        _ = InitializeProcThreadAttributeList(0, 1, 0, ref size);
        if (size == 0)
            throw LastError("无法获取进程属性缓冲区大小。");

        var attributes = Marshal.AllocHGlobal(checked((nint)size));
        nint handles = 0;
        var initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                throw LastError("无法初始化子进程句柄白名单。");
            initialized = true;
            handles = Marshal.AllocHGlobal(IntPtr.Size * 2);
            Marshal.WriteIntPtr(handles, 0, input.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, output.DangerousGetHandle());
            // 只继承 NUL 与日志文件句柄，不把 GUI 的其他句柄或管道交给子进程。
            if (!UpdateProcThreadAttribute(attributes, 0, 0x00020002, handles, (nuint)(IntPtr.Size * 2), 0, 0))
                throw LastError("无法设置子进程句柄白名单。");

            var startup = new StartupInfoEx
            {
                Startup = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100,
                    StandardInput = input.DangerousGetHandle(), StandardOutput = output.DangerousGetHandle(),
                    StandardError = output.DangerousGetHandle()
                },
                AttributeList = attributes
            };
            var commandLine = new StringBuilder();
            AppendArgument(commandLine, executable);
            foreach (var argument in arguments)
            {
                commandLine.Append(' ');
                AppendArgument(commandLine, argument);
            }
            const uint createNoWindow = 0x08000000, extendedStartupInfoPresent = 0x00080000;
            if (!CreateProcessW(executable, commandLine, 0, 0, true, createNoWindow | extendedStartupInfoPresent,
                    0, workingDirectory, ref startup, out var created))
                throw LastError($"无法启动进程：{executable}。日志：{logPath}");

            using var thread = new SafeWaitHandle(created.Thread, ownsHandle: true);
            return new WindowsChildProcess(created.ProcessId, new SafeProcessHandle(created.Process, ownsHandle: true));
        }
        finally
        {
            if (initialized)
                DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(attributes);
        }
    }

    public ProcessIdentity ReadIdentity()
    {
        if (!GetProcessTimes(_handle, out var creation, out _, out _, out _))
            throw LastError($"无法读取进程 {Pid} 的启动时间。");
        var image = new StringBuilder(32768);
        var size = (uint)image.Capacity;
        if (!QueryFullProcessImageNameW(_handle, 0, image, ref size))
            throw LastError($"无法读取进程 {Pid} 的可执行文件路径。");
        return new ProcessIdentity(Pid, creation, image.ToString());
    }

    public static WindowsChildProcess? OpenVerified(ProcessIdentity identity, bool allowTerminate = false) =>
        OpenVerifiedCore(identity, allowTerminate, treatReusedPidAsExited: false);

    public static bool IsStillRunning(ProcessIdentity identity, bool treatReusedPidAsExited)
    {
        using var process = OpenVerifiedCore(identity, allowTerminate: false, treatReusedPidAsExited);
        return process is not null;
    }

    private static WindowsChildProcess? OpenVerifiedCore(ProcessIdentity identity, bool allowTerminate, bool treatReusedPidAsExited)
    {
        if (identity.Pid == 0 || identity.CreationFileTime <= 0 || !Path.IsPathFullyQualified(identity.ExecutablePath))
            throw new IOException("进程记录不完整，拒绝操作。");
        var process = OpenActive(identity.Pid, allowTerminate);
        if (process is null)
            return null;
        try
        {
            var current = process.ReadIdentity();
            // 只读恢复检查可以确认同一 PID 上的更新进程属于另一实例；停止仍要求完整身份匹配。
            if (treatReusedPidAsExited && current.CreationFileTime > identity.CreationFileTime)
            {
                process.Dispose();
                return null;
            }
            if (current.CreationFileTime != identity.CreationFileTime ||
                !string.Equals(current.ExecutablePath, identity.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"PID {identity.Pid} 的启动时间或程序路径不符，未发送停止指令。");
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public static bool IsRunningExecutable(uint pid, string executablePath)
    {
        using var process = OpenActive(pid, allowTerminate: false);
        return process is not null && string.Equals(process.ReadIdentity().ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase);
    }

    private static WindowsChildProcess? OpenActive(uint pid, bool allowTerminate)
    {
        const uint query = 0x1000, synchronize = 0x100000, terminate = 1;
        var handle = OpenProcess(query | synchronize | (allowTerminate ? terminate : 0u), false, pid);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == 87) // 该 PID 已不存在。
                return null;
            throw new Win32Exception(error, $"无法核对 PID {pid}，未发送停止指令。");
        }

        var process = new WindowsChildProcess(pid, handle);
        try
        {
            if (!process.WaitForExit(0))
                return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
        process.Dispose();
        return null;
    }

    public bool WaitForExit(uint milliseconds) => WaitForSingleObject(_handle, milliseconds) switch
    {
        0 => true,
        258 => false,
        _ => throw LastError($"无法等待进程 {Pid} 退出。")
    };

    public uint ExitCode => GetExitCodeProcess(_handle, out var code)
        ? code : throw LastError($"无法读取进程 {Pid} 的退出码。");

    public void Terminate(uint timeoutMilliseconds)
    {
        // 使用已核对的原始进程句柄停止，不用 PID 重新查找进程，也不停止进程树。
        if (WaitForExit(0))
            return;
        if (!TerminateProcess(_handle, 1))
        {
            var error = Marshal.GetLastWin32Error();
            if (!WaitForExit(0))
                throw new Win32Exception(error, $"无法终止 PID {Pid}。");
            return;
        }
        if (!WaitForExit(timeoutMilliseconds))
            throw new TimeoutException($"未能确认 PID {Pid} 已退出。");
    }

    // 关闭本工具的句柄不会关闭子进程；子进程仍持有自己的日志文件句柄。
    public void Dispose() => _handle.Dispose();

    private static Win32Exception LastError(string message) => new(Marshal.GetLastWin32Error(), message);

    private static void AppendArgument(StringBuilder line, string argument)
    {
        line.Append('"');
        var slashes = 0;
        foreach (var ch in argument)
        {
            if (ch == '\\')
            {
                slashes++;
                continue;
            }
            line.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes);
            line.Append(ch);
            slashes = 0;
        }
        line.Append('\\', slashes * 2).Append('"');
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Size; public nint Descriptor; public int InheritHandle; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public ushort ShowWindow, ReservedSize;
        public nint ReservedData, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Startup; public nint AttributeList; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, ref SecurityAttributes security,
        uint creation, uint attributes, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(nint list, uint count, uint flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returnedSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string executable, StringBuilder commandLine, nint processSecurity, nint threadSecurity,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, nint environment, string directory, ref StartupInfoEx startup, out ProcessInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder name, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
}
