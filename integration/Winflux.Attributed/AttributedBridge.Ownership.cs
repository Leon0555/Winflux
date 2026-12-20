using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Service;

// Only the packet thread owns the lookup buffer. The startup probe uses its own table.
internal sealed partial class AttributedBridge
{
    internal readonly record struct TcpOwner(int Pid, long Bound);
    private readonly OwnerTable owners = new();
    internal long ConfirmedOwners, MissingOwners;
    [DllImport("iphlpapi.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetExtendedTcpTable([Out] byte[] buffer, ref int size, bool sorted, int family, int tableClass, int reserved);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern void GetSystemTimePreciseAsFileTime(out long time);

    // x64 MIB_TCPTABLE_OWNER_MODULE: aligned header, TCP row, creation FILETIME and module array.
    private sealed class OwnerTable
    {
        private byte[] buffer = new byte[128 * 1024];
        internal TcpOwner? Read(Tuple4 key, int state = 3)
        {
            int size = buffer.Length;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                uint error = GetExtendedTcpTable(buffer, ref size, false, 2, 8, 0);
                if (error == 0 && size >= 8 && size <= buffer.Length)
                    return Match(buffer.AsSpan(0, size), key.Local, key.Source, key.Remote, key.Destination, state);
                if (error != 122 || size <= buffer.Length || size > 8 * 1024 * 1024)
                    return null;
                buffer = new byte[size];
            }
            return null;
        }
    }

    internal static TcpOwner? Match(ReadOnlySpan<byte> data, uint ip, ushort port, uint peer, ushort dest, int state = 3)
    {
        if (data.Length < 8)
            return null;
        int n = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (n < 1 || n > (data.Length - 8) / 160)
            return null;
        TcpOwner? found = null;
        for (int i = 0; i < n; i++)
        {
            var row = data.Slice(8 + i * 160, 160);
            if (BinaryPrimitives.ReadUInt16BigEndian(row[8..]) != port || BinaryPrimitives.ReadUInt16BigEndian(row[16..]) != dest ||
                BinaryPrimitives.ReadUInt32BigEndian(row[4..]) != ip || BinaryPrimitives.ReadUInt32BigEndian(row[12..]) != peer)
                continue;
            var current = new TcpOwner(BinaryPrimitives.ReadInt32LittleEndian(row[20..]), BinaryPrimitives.ReadInt64LittleEndian(row[24..]));
            if (found != null || current.Pid <= 4 || current.Bound <= 0 || BinaryPrimitives.ReadInt32LittleEndian(row) != state)
                return null;
            found = current;
        }
        return found;
    }

    internal static bool Valid(TcpOwner first, TcpOwner? second, ulong birth, ulong verifiedBirth, long packetTime, bool alive, bool sameImage, bool conflict)
        => alive && sameImage && !conflict && first.Pid > 4 && birth > 0 && birth == verifiedBirth && first.Bound > 0 &&
          birth <= (ulong)first.Bound && first.Bound <= packetTime && second == first;

    private static long PacketTime(long at)
    {
        GetSystemTimePreciseAsFileTime(out long now);
        var delay = Stopwatch.GetElapsedTime(at);
        return delay.Ticks < 0 || delay > TimeSpan.FromSeconds(3) ? 0 : now - delay.Ticks;
    }

    private Connection? LookupMissing(Tuple4 key, long at, long previous)
    {
        if (at <= previous || Volatile.Read(ref disposed) != 0)
            return null;
        lock (events)
            if (events.ContainsKey(key))
                return null; // never override a stale, closed or conflicting event
        Interlocked.Increment(ref MissingOwners);
        if (owners.Read(key) is not { } row)
            return null;
        using var proc = OpenProcess(0x101000, false, row.Pid);
        if (proc.IsInvalid)
            return null;
        try
        {
            ulong birth = QuiescenceProcessProbe.Created(proc);
            if (!QuiescenceProcessProbe.IsRunning(proc) || !Valid(row, row, birth, birth, PacketTime(at), true, true, false))
                return null;
            return new Connection(at, 0, row.Pid) { Birth = birth, Bound = row.Bound, Image = QuiescenceProcessProbe.Image(proc) };
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private bool RecheckOwner(Connection sample, Tuple4 key, SafeProcessHandle proc, string path)
    {
        var second = owners.Read(key);
        var birth = QuiescenceProcessProbe.Created(proc);
        var packetTime = PacketTime(sample.At);
        lock (events)
        {
            if (!Valid(new(sample.Pid, sample.Bound), second, sample.Birth, birth, packetTime,
                QuiescenceProcessProbe.IsRunning(proc), string.Equals(path, sample.Image, StringComparison.OrdinalIgnoreCase),
                events.ContainsKey(key) || disposed != 0))
                return false;
            events.Add(key, sample);
            Interlocked.Increment(ref ConfirmedOwners);
            return true;
        }
    }

    // No external probe or driver handle. Verify exact lookup, time base and process access before accepting Start.
    internal static bool CheckOwnership()
    {
        if (!Environment.Is64BitProcess)
            return false;
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token).AsTask().GetAwaiter().GetResult();
            using var peer = listener.AcceptTcpClientAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            var key = new Tuple4(0x7f000001, (ushort)((IPEndPoint)client.Client.LocalEndPoint!).Port, 0x7f000001, (ushort)((IPEndPoint)listener.LocalEndpoint).Port);
            var table = new OwnerTable();
            if (table.Read(key, 5) is not { } first || first.Pid != Environment.ProcessId)
                return false;
            using var proc = OpenProcess(0x101000, false, first.Pid);
            if (proc.IsInvalid)
                return false;
            ulong birth = QuiescenceProcessProbe.Created(proc);
            GetSystemTimePreciseAsFileTime(out long time);
            return Valid(first, table.Read(key, 5), birth, QuiescenceProcessProbe.Created(proc), time,
                QuiescenceProcessProbe.IsRunning(proc), string.Equals(Environment.ProcessPath, QuiescenceProcessProbe.Image(proc), StringComparison.OrdinalIgnoreCase), false);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
