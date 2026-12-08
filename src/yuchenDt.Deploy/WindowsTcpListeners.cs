using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace yuchenDt.Deploy;

internal sealed record TcpListenerOwner(IPEndPoint Endpoint, uint ProcessId);

internal enum ProcessListenerState { Exited, NotListening, Listening }

internal static class WindowsTcpListeners
{
    private const uint ErrorInsufficientBuffer = 122;
    private const int OwnerPidListenerTable = 3; // TCP_TABLE_OWNER_PID_LISTENER：只返回监听套接字。

    public static IReadOnlyList<TcpListenerOwner> Read()
    {
        var listeners = new List<TcpListenerOwner>();
        ReadFamily(AddressFamily.InterNetwork, listeners);
        if (Socket.OSSupportsIPv6)
            ReadFamily(AddressFamily.InterNetworkV6, listeners);
        return listeners;
    }

    public static ProcessListenerState InspectProcess(ProcessIdentity identity, int port)
    {
        // 先核对可执行路径和创建时间，取监听快照后再用原进程句柄确认未退出，避免 PID 复用导致误报。
        using var process = WindowsChildProcess.OpenVerified(identity);
        if (process is null)
            return ProcessListenerState.Exited;
        var listening = Read().Any(listener => listener.Endpoint.Port == port && listener.ProcessId == process.Pid);
        if (process.WaitForExit(0))
            return ProcessListenerState.Exited;
        return listening ? ProcessListenerState.Listening : ProcessListenerState.NotListening;
    }

    private static void ReadFamily(AddressFamily family, List<TcpListenerOwner> listeners)
    {
        var table = ReadTable(family);
        var ipv6 = family == AddressFamily.InterNetworkV6;
        // MIB_TCPTABLE_OWNER_PID / MIB_TCP6TABLE_OWNER_PID 由 DWORD 条目数和按 DWORD 对齐的行组成。
        var rowSize = ipv6 ? 56 : 24;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        if (count > (table.Length - sizeof(uint)) / rowSize)
            throw new InvalidDataException("系统返回的 TCP 监听表长度与条目数不符。");

        for (var index = 0; index < (int)count; index++)
        {
            var row = table.AsSpan(sizeof(uint) + index * rowSize, rowSize);
            // 地址、端口和 IPv6 scope ID 使用网络字节序；Windows 的 PID 则是本机 DWORD。
            var address = ipv6
                ? new IPAddress(row[..16], BinaryPrimitives.ReadUInt32BigEndian(row[16..]))
                : new IPAddress(row.Slice(4, 4));
            var port = BinaryPrimitives.ReadUInt16BigEndian(row[(ipv6 ? 20 : 8)..]);
            var pid = BinaryPrimitives.ReadUInt32LittleEndian(row[^4..]);
            listeners.Add(new TcpListenerOwner(new IPEndPoint(address, port), pid));
        }
    }

    private static byte[] ReadTable(AddressFamily family)
    {
        byte[]? table = null;
        var size = 0;
        for (var attempt = 0; ; attempt++)
        {
            var error = GetExtendedTcpTable(table, ref size, false, (uint)family, OwnerPidListenerTable, 0);
            if (error == 0)
                return table ?? throw new InvalidDataException("系统未返回 TCP 监听表。");
            // 查询所需大小后，监听者可能增加；最多重试三次缓冲区分配。
            if (error != ErrorInsufficientBuffer || attempt >= 3)
                throw new Win32Exception(unchecked((int)error));
            if (size < sizeof(uint))
                throw new InvalidDataException("系统返回的 TCP 监听表缓冲区大小异常。");
            table = new byte[size];
        }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order,
        uint addressFamily, int tableClass, uint reserved);
}
