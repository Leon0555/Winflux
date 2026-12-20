using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed partial class AttributedBridge
{
    private sealed class Flow(Tuple4 key, Connection owner, uint syn, AttributedDecision decision)
    {
        internal readonly Tuple4 Key = key;
        internal readonly Connection Owner = owner;
        internal readonly uint Syn = syn;
        internal readonly AttributedDecision Decision = decision;
        internal Socket? Lease;
        internal ushort Alias;
        internal ulong Route;
        internal bool Claimed;
        internal long Completed;
    }
    private readonly Dictionary<Tuple4, Flow> active = new();
    private readonly Dictionary<int, Flow> aliases = new();

    private void Forward()
    {
        byte[] f = new byte[65535];
        var address = new WinDivertAddress(new byte[WinDivertAddress.Size]);
        while (WinDivertRecv(network, f, (uint)f.Length, out uint size, address.Buffer))
        {
            int off = 4 * (f[0] & 15);
            if (size < off + 20 || off < 20 || (f[0] >> 4) != 4 || f[9] != 6 || !address.IsOutboundCapture)
                throw new InvalidDataException("Unexpected IPv4 TCP packet.");
            var result = Translate(f, off, address);
            if (result == ExperimentalAction.Block)
                continue;
            if (result == ExperimentalAction.Proxy && !WinDivertHelperCalcChecksums(f, size, address.Buffer, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (!WinDivertSend(network, f, size, out uint sent, address.Buffer) || sent != size)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private ExperimentalAction Translate(byte[] f, int off, WinDivertAddress address)
    {
        var key = Tuple4.FromPacket(f, off);
        if (address.IsLoopback)
        {
            lock (active)
            {
                if (key.Source != relayPort || !aliases.TryGetValue(key.Destination, out var reply))
                    return ExperimentalAction.Block;
                BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(12), reply.Key.Remote);
                BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(16), reply.Key.Local);
                BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(off), reply.Key.Destination);
                BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(off + 2), reply.Key.Source);
                address.RestoreInboundRoute(reply.Route);
                return ExperimentalAction.Proxy;
            }
        }

        Flow? flow;
        lock (active)
            active.TryGetValue(key, out flow);
        if ((f[off + 13] & 18) == 2)
        {
            uint syn = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(off + 4));
            if (flow == null || flow.Syn != syn || Interlocked.Read(ref flow.Owner.Closed) != 0)
            {
                long previous = flow?.Owner.At ?? 0;
                if (flow != null)
                    lock (active)
                        Retire(flow);
                var sample = Find(key, address.Timestamp, previous);
                sample ??= LookupMissing(key, address.Timestamp, previous);
                if (sample == null)
                    return ExperimentalAction.Block;
                var decision = Decide(sample, key);
                flow = new Flow(key, sample, syn, decision);
                lock (active)
                {
                    if (Volatile.Read(ref disposed) != 0)
                        return ExperimentalAction.Block;
                    if (decision.Action == ExperimentalAction.Direct)
                    {
                        lock (events)
                            sample.Released = true;
                    }
                    else if (decision.Action == ExperimentalAction.Proxy)
                    {
                        if (decision.Context == null)
                            throw new InvalidDataException("Missing route.");
                        // Keep the return tuple reserved until the relay and its queued FINs are done.
                        var lease = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                        try
                        {
                            lease.ExclusiveAddressUse = true;
                            lease.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                            flow.Alias = (ushort)((IPEndPoint)lease.LocalEndPoint!).Port;
                            flow.Route = address.NetworkRoute;
                            flow.Lease = lease;
                            aliases.Add(flow.Alias, flow);
                        }
                        catch
                        {
                            lease.Dispose();
                            throw;
                        }
                    }
                    active.Add(key, flow);
                }
            }
        }
        // No opening SYN in this run: existing connections and replies to inbound connections pass through.
        if (flow == null || flow.Decision.Action == ExperimentalAction.Direct)
            return ExperimentalAction.Direct;
        if (flow.Decision.Action != ExperimentalAction.Proxy)
            return ExperimentalAction.Block;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(12), 0x7f000001);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(16), 0x7f000001);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(off), flow.Alias);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(off + 2), (ushort)relayPort);
        return ExperimentalAction.Proxy;
    }

    public bool TryClaim(Socket accepted, out DailyRedirectContext? context)
    {
        context = null;
        if (accepted.LocalEndPoint is not IPEndPoint here || !here.Address.Equals(IPAddress.Loopback) ||
            here.Port != relayPort || accepted.RemoteEndPoint is not IPEndPoint peer || !peer.Address.Equals(IPAddress.Loopback))
            return false;
        lock (active)
        {
            if (!aliases.TryGetValue(peer.Port, out var flow) || flow.Claimed || flow.Decision.Context == null)
                return false;
            flow.Claimed = true;
            context = flow.Decision.Context;
            return true;
        }
    }

    public void Complete(int port, DailyRedirectContext context)
    {
        lock (active)
            if (aliases.TryGetValue(port, out var flow) && ReferenceEquals(context, flow.Decision.Context))
                flow.Completed = Stopwatch.GetTimestamp();
    }

    private static bool Expired(Flow flow, long now)
    {
        long ended = flow.Lease == null ? Interlocked.Read(ref flow.Owner.Closed) : flow.Completed;
        if (ended != 0)
            return now - ended >= Stopwatch.Frequency;
        // A missing CONNECT can also mean no CLOSE. These entries only cache the opening
        // handshake, never a relay. Established direct traffic needs no translation.
        if (flow.Lease == null && flow.Owner.Birth != 0)
            return now - flow.Owner.At >= 120 * Stopwatch.Frequency;
        return flow.Lease != null && !flow.Claimed && now - flow.Owner.At >= 10 * Stopwatch.Frequency;
    }

    private void Sweep()
    {
        lock (active)
        {
            long now = Stopwatch.GetTimestamp();
            foreach (var f in active.Values.Where(f => Expired(f, now)).ToArray())
                Retire(f);
            lock (events)
            {
                foreach (var (key, sample) in events)
                    if (now - sample.At > 10 * Stopwatch.Frequency && (!active.TryGetValue(key, out var f) || f.Owner != sample))
                        events.Remove(key);
            }
        }
    }

    private void Retire(Flow flow)
    {
        if (!active.Remove(flow.Key))
            return;
        if (flow.Lease != null)
        {
            aliases.Remove(flow.Alias);
            flow.Lease.Dispose();
        }
        lock (events)
            if (events.TryGetValue(flow.Key, out var sample) && sample == flow.Owner)
                events.Remove(flow.Key);
    }
}
