using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using AppRoute.Contracts;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Service;

// The broker loads this only after verifying the fixed, protected WinDivert payload.
internal sealed partial class AttributedBridge : IAttributedBridge
{
    private const string Library = "WinDivert.dll";

    static AttributedBridge()
    {
        NativeLibrary.SetDllImportResolver(typeof(AttributedBridge).Assembly,
            (name, assembly, search) => name == Library
                ? NativeLibrary.Load(Path.Combine(InstallLocation.DriverRoot, Library), assembly,
                    DllImportSearchPath.System32 | DllImportSearchPath.UseDllDirectoryForDependencies)
                : IntPtr.Zero);
    }
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
    [DllImport(Library, SetLastError = true), DefaultDllImportSearchPaths(Search)]
    private static extern IntPtr WinDivertOpen(string filter, int layer, short priority, ulong flags);
    [DllImport(Library, SetLastError = true), DefaultDllImportSearchPaths(Search)]
    private static extern bool WinDivertRecv(IntPtr handle, [Out] byte[]? packet, uint capacity, out uint length, [Out] byte[] address);
    [DllImport(Library, SetLastError = true), DefaultDllImportSearchPaths(Search)]
    private static extern bool WinDivertSend(IntPtr handle, byte[] packet, uint length, out uint sent, byte[] address);
    [DllImport(Library, SetLastError = true), DefaultDllImportSearchPaths(Search)]
    private static extern bool WinDivertHelperCalcChecksums(byte[] packet, uint length, byte[] address, ulong flags);
    [DllImport(Library, SetLastError = true), DefaultDllImportSearchPaths(Search)]
    private static extern bool WinDivertShutdown(IntPtr handle, int direction);
    [DllImport(Library, SetLastError = true), DefaultDllImportSearchPaths(Search)]
    private static extern bool WinDivertClose(IntPtr handle);
    [DllImport(Library, SetLastError = true), DefaultDllImportSearchPaths(Search)]
    private static extern bool WinDivertGetParam(IntPtr handle, int key, out ulong value);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    private readonly int relayPort;
    private readonly SecurityIdentifier owner;
    private readonly ProtocolBlocks blocks = new();
    private readonly Func<int, string, IPEndPoint, AttributedDecision> resolve;
    private readonly TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IntPtr sockets, network;
    private readonly Thread observer, forwarder;
    private readonly Timer? sweep;
    private int disposed;
    public Task Failure => failed.Task;
    public bool Healthy => Volatile.Read(ref disposed) == 0 && !Failure.IsCompleted && observer.IsAlive && forwarder.IsAlive;

    public void ReplaceProtocolBlocks(ExperimentalDriverPolicy policy)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var plan = new ProtocolBlockPlan(policy);
        if (!owner.Equals(new SecurityIdentifier(plan.OwnerSid, 0)))
            throw new InvalidDataException("Protocol block owner differs from the running account.");
        blocks.Replace(plan);
    }

    public AttributedBridge(int relayPort, string ownerSid, Func<int, string, IPEndPoint, AttributedDecision> resolve)
    {
        if (relayPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(relayPort));
        this.relayPort = relayPort;
        this.resolve = resolve;
        owner = new SecurityIdentifier(ownerSid);
        observer = new Thread(() => Run(Observe)) { IsBackground = true, Name = "Winflux TCP owners" };
        forwarder = new Thread(() => Run(Forward)) { IsBackground = true, Name = "Winflux IPv4 relay" };
        try
        {
            sockets = Open($"(event == CONNECT or event == {(byte)DivertEvent.SocketClose}) and protocol == 6",
                DivertLayer.Socket, DivertOpenFlags.ObserveOnly, firstOpen: true);
            observer.Start();
            network = Open("outbound and ip and tcp and (!loopback or (ip.SrcAddr == 127.0.0.1 and " +
                $"ip.DstAddr == 127.0.0.1 and tcp.SrcPort == {relayPort}))", DivertLayer.Network, DivertOpenFlags.None);
            forwarder.Start();
            sweep = new Timer(_ => Sweep(), null, 1000, 1000);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static IntPtr Open(string filter, DivertLayer layer, DivertOpenFlags flags, bool firstOpen = false)
    {
#if WINFLUX_OWNER_TRIAL
        flags |= DivertOpenFlags.NoInstall; // Standalone VM trial may only use an already loaded driver.
#endif
        var handle = WinDivertOpen(filter, (int)layer, 0, (ulong)flags);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            int error = Marshal.GetLastPInvokeError();
            // Only the first failed open proves there was never a capture handle.
            if (firstOpen)
                throw new DailyDriverOpenException(error);
            throw new Win32Exception(error);
        }
        if (WinDivertGetParam(handle, 3, out ulong major) && major == 2 &&
           WinDivertGetParam(handle, 4, out ulong minor) && minor == 2)
            return handle;
        WinDivertClose(handle);
        throw new InvalidDataException("Unsupported WinDivert version.");
    }

    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception) { /* Both a failed receive and an unexpected end invalidate the bridge. */ }
        if (Volatile.Read(ref disposed) == 0)
            failed.TrySetResult();
    }

    private readonly record struct Tuple4(uint Local, ushort Source, uint Remote, ushort Destination)
    {
        internal static Tuple4 FromSocket(byte[] buffer)
        {
            var address = new WinDivertAddress(buffer);
            return new(address.LocalIPv4, address.LocalPort, address.RemoteIPv4, address.RemotePort);
        }

        internal static Tuple4 FromPacket(byte[] f, int off) => new(BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(12)),
            BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(off)), BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(16)),
            BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(off + 2)));
        public IPEndPoint Peer()
        {
            Span<byte> ip = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(ip, Remote);
            return new IPEndPoint(new IPAddress(ip), Destination);
        }
    }

    private sealed class Connection(long at, ulong endpoint, int pid)
    {
        internal readonly long At = at;
        internal readonly ulong Endpoint = endpoint;
        internal readonly int Pid = pid;
        internal long Closed;
        internal bool Released;
        internal ulong Birth;
        internal long Bound;
        internal string? Image;
    }
    private readonly Dictionary<Tuple4, Connection> events = new();

    private void Observe()
    {
        var address = new WinDivertAddress(new byte[WinDivertAddress.Size]);
        while (WinDivertRecv(sockets, null, 0, out _, address.Buffer))
        {
            if (address.IsIPv6)
                continue; // IPv6 is outside this adapter.
            var key = Tuple4.FromSocket(address.Buffer);
            if (key.Source == 0 || key.Destination == 0 || key.Remote >> 24 == 127 || key.Remote == 0)
                continue;
            long at = address.Timestamp;
            ulong endpoint = address.EndpointId;
            int pid = address.ProcessId;
            lock (events)
            {
                events.TryGetValue(key, out var old);
                if (address.Event == DivertEvent.SocketClose)
                {
                    if (old == null)
                        events[key] = new Connection(at, endpoint, pid) { Closed = Stopwatch.GetTimestamp() };
                    else if (old.Birth != 0 && at >= old.At)
                        Interlocked.Exchange(ref old.Closed, Stopwatch.GetTimestamp());
                    if (old != null && old.Endpoint == endpoint)
                        Interlocked.Exchange(ref old.Closed, Stopwatch.GetTimestamp());
                    continue;
                }
                // Reinjecting a direct SYN may also report a kernel CONNECT for that same tuple.
                if (old != null && (old.At >= at || (pid == 4 && old.Released && old.Closed == 0)))
                    continue;
                events[key] = new Connection(at, endpoint, pid);
                Monitor.PulseAll(events);
            }
        }
    }

    private Connection? Find(Tuple4 key, long at, long previous)
    {
        long start = Stopwatch.GetTimestamp();
        lock (events)
        {
            while (true)
            {
                if (events.TryGetValue(key, out var sample) && sample.At > previous && sample.At <= at &&
                    at - sample.At <= Stopwatch.Frequency * 3 && sample.Endpoint != 0 && sample.Closed == 0)
                    return sample;
                // Give an already queued socket notification priority, then verify the live TCP row.
                int left = 2 - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (left <= 0 || Volatile.Read(ref disposed) != 0 || !Monitor.Wait(events, left))
                    return null;
            }
        }
    }

    private AttributedDecision Decide(Connection sample, Tuple4 key, long udpBindTime = 0)
    {
        var direct = new AttributedDecision(ExperimentalAction.Direct, null);
        var block = new AttributedDecision(ExperimentalAction.Block, null);
        if (sample.Pid == 4)
            return udpBindTime == 0 ? direct : block;
        if (sample.Pid <= 0)
            return block;
        string path;
        try
        {
            using var process = OpenProcess(0x101000, false, sample.Pid); // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
            if (process.IsInvalid || !QuiescenceProcessProbe.IsRunning(process))
                return block;
            path = QuiescenceProcessProbe.Image(process);
            if (udpBindTime != 0)
            {
                ulong created = QuiescenceProcessProbe.Created(process);
                if (udpBindTime < 0 || created == 0 || created > (ulong)udpBindTime)
                    return block;
            }
            if (sample.Birth != 0 && !RecheckOwner(sample, key, process, path))
                return block;
            if (sample.Pid == Environment.ProcessId)
                return string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ? direct : block;
            if (!OpenProcessToken(process, 8, out var token))
                return block;
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                if (!QuiescenceProcessProbe.IsRunning(process) || identity.User == null)
                    return block;
                if (identity.User != owner)
                    return direct;
            }
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException or System.Security.SecurityException)
        {
            return block;
        }
        try
        {
            return resolve(sample.Pid, path, key.Peer());
        }
        catch (InvalidDataException)
        {
            return block;
        } // An invalid path or revoked run never authorizes direct traffic.
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        sweep?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        lock (events)
            Monitor.PulseAll(events);
        if (network != IntPtr.Zero)
            WinDivertShutdown(network, 1);
        if (sockets != IntPtr.Zero)
            WinDivertShutdown(sockets, 1);
        bool stopped = (!forwarder.IsAlive || forwarder.Join(2500)) & (!observer.IsAlive || observer.Join(2500));
        if (network != IntPtr.Zero)
            stopped &= WinDivertClose(network);
        if (sockets != IntPtr.Zero)
            stopped &= WinDivertClose(sockets);
        lock (active)
        {
            foreach (var flow in active.Values)
                flow.Lease?.Dispose();
            active.Clear();
            aliases.Clear();
        }
        lock (events)
            events.Clear();
        blocks.Dispose();
        if (!stopped)
            throw new IOException("Could not verify transport shutdown.");
    }
}
