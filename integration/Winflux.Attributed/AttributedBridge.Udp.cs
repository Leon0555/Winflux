using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace AppRoute.Service;

internal sealed partial class AttributedBridge
{
    [DllImport("iphlpapi.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetExtendedUdpTable([Out] byte[] buffer, ref int size,
        bool sorted, int family, int tableClass, int reserved);

    internal readonly record struct UdpBinding(uint Address, int Pid, long Bound);

    // x64 MIB_UDPTABLE_OWNER_MODULE. The owner is the process that bound the socket.
    // A wildcard address also matches. Never break a tie by process, rule or event order.
    internal static UdpBinding? MatchUdp(ReadOnlySpan<byte> data, uint local, ushort port)
    {
        const int header = 8, width = 160;
        if (data.Length < header || port == 0 || local == 0)
            return null;
        int count = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (count < 1 || count > (data.Length - header) / width)
            return null;
        UdpBinding? result = null;
        for (int i = 0; i < count; i++)
        {
            var row = data.Slice(header + i * width, width);
            if (BinaryPrimitives.ReadUInt16BigEndian(row[4..]) != port)
                continue;
            uint address = BinaryPrimitives.ReadUInt32BigEndian(row);
            if (address != 0 && address != local)
                continue;
            int pid = BinaryPrimitives.ReadInt32LittleEndian(row[8..]);
            long bound = BinaryPrimitives.ReadInt64LittleEndian(row[16..]);
            if (result != null || pid <= 4 || bound <= 0)
                return null;
            result = new UdpBinding(address, pid, bound);
        }
        return result;
    }

    private sealed class UdpTable
    {
        private byte[] buffer = new byte[64 * 1024];

        internal UdpBinding? Read(Tuple4 key)
        {
            lock (this)
            {
                int size = buffer.Length;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    uint error = GetExtendedUdpTable(buffer, ref size, false, 2, 2, 0);
                    if (error == 0 && size >= 8 && size <= buffer.Length)
                        return MatchUdp(buffer.AsSpan(0, size), key.Local, key.Source);
                    if (error != 122 || size <= buffer.Length || size > 8 * 1024 * 1024)
                        return null;
                    buffer = new byte[size];
                }
                return null;
            }
        }
    }

    internal static bool CheckUdpOwnership()
    {
        // A local bind only. No DNS packet or driver handle.
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var key = new Tuple4(0x7f000001, (ushort)((IPEndPoint)socket.LocalEndPoint!).Port, 0, 0);
            var table = new UdpTable();
            GetSystemTimePreciseAsFileTime(out long now);
            return table.Read(key) is { } first && first.Pid == Environment.ProcessId &&
                first.Bound <= now && first == table.Read(key);
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
