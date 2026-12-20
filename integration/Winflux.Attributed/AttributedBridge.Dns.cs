using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed partial class DailyAttributedRuntime
{
    internal static DailyAttributedRuntime CreateAttributed(DailyStore store, string owner,
        DailyRecentConnections recent)
    {
        DailyAttributedRuntime? runtime = null;
        runtime = new DailyAttributedRuntime(store, owner, recent,
            () => AttributedBridge.CheckOwnership() && AttributedBridge.CheckUdpOwnership(),
            (port, sid, resolve) => new AttributedBridge.DnsBridge(
                new AttributedBridge(port, sid, resolve), runtime!.DnsRoute));
        return runtime;
    }

    internal DailyRoute DnsRoute(DailyRedirectContext context) =>
        (maps ?? throw new InvalidDataException("Inactive publication.")).Resolve(run, instance, context);
}

internal sealed partial class AttributedBridge
{
    // DNS uses the same process decision and immutable publication as TCP. The original
    // packet may only leave on a verified Direct decision. All handles belong to this run.
    internal sealed partial class DnsBridge : IAttributedBridge
    {
        private readonly AttributedBridge tcp;
        private readonly Func<DailyRedirectContext, DailyRoute> route;
        private readonly ProtectedDns resolver = new();
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentDictionary<Tuple4, Connection> flows = new();
        private readonly ConcurrentDictionary<Tuple4, Connection> connects = new();
        private readonly ConcurrentDictionary<int, Task> tasks = new();
        private readonly List<(nint Handle, Thread Reader)> observers = new();
        private nint udp;
        private ExperimentalDriverPolicy? installed;
        private int closing, seen;
        private readonly UdpTable bindings = new();
        private long observingSince;
        private const int MaxOwners = 4096;
        private const int MaxPending = 96;
        partial void Record(string action, long value);

        public bool Healthy => Volatile.Read(ref closing) == 0 && tcp.Healthy &&
            observers.Count == 3 && observers.All(o => o.Reader.IsAlive);
        public Task Failure => tcp.Failure;
        public bool TryClaim(Socket accepted, out DailyRedirectContext? context) => tcp.TryClaim(accepted, out context);
        public void Complete(int port, DailyRedirectContext context) => tcp.Complete(port, context);
        public void ReplaceProtocolBlocks(ExperimentalDriverPolicy policy)
        {
            if (!Healthy)
                throw new IOException("DNS observer not ready");
            tcp.ReplaceProtocolBlocks(policy);
            installed = policy;
        }

        internal DnsBridge(AttributedBridge bridge, Func<DailyRedirectContext, DailyRoute> resolveRoute)
        {
            tcp = bridge;
            route = resolveRoute;
            try
            {
                string endpoints = string.Join(" or ", ProtectedDns.Hosts.Keys.Select(server => $"remoteAddr == {server}"));
                string addresses = string.Join(" or ", ProtectedDns.Hosts.Keys.Select(server => $"ip.DstAddr == {server}"));
                string owners = $"protocol == 17 and remotePort == 53 and ({endpoints})";
                Start(DivertLayer.Socket, $"event == CONNECT and {owners}");
                Start(DivertLayer.Flow, owners);
                GetSystemTimePreciseAsFileTime(out observingSince);
                Start(DivertLayer.Network, $"outbound and !loopback and ip and udp and udp.DstPort == 53 and ({addresses})");
                tcp.blocks.CapturingDns = true;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Start(DivertLayer layer, string filter)
        {
            var flags = DivertOpenFlags.NoInstall;
            if (layer != DivertLayer.Network)
                flags |= DivertOpenFlags.ObserveOnly;
            var handle = Open(filter, layer, flags);
            if (layer == DivertLayer.Network)
                udp = handle;
            var reader = new Thread(() =>
            {
                try
                {
                    if (layer == DivertLayer.Network)
                        ReadPackets();
                    else
                        ReadOwners(handle, layer);
                }
                catch (Exception) { /* An unexpected receive failure invalidates this run. */ }
                if (Volatile.Read(ref closing) == 0)
                    tcp.failed.TrySetResult();
            })
            {
                IsBackground = true,
                Name = "Winflux DNS layer " + (int)layer
            };
            try
            {
                reader.Start();
            }
            catch
            {
                WinDivertClose(handle);
                throw;
            }
            observers.Add((handle, reader));
        }

        private void ReadOwners(nint handle, DivertLayer layer)
        {
            var address = new WinDivertAddress(new byte[WinDivertAddress.Size]);
            var table = layer == DivertLayer.Flow ? flows : connects;
            while (WinDivertRecv(handle, null, 0, out _, address.Buffer))
            {
                var key = Tuple4.FromSocket(address.Buffer);
                long stamp = address.Timestamp;
                int pid = address.ProcessId;
                ulong endpoint = address.EndpointId;
                if (key.Source == 0 || pid <= 0 || endpoint == 0 || address.IsIPv6)
                    continue;
                if (layer == DivertLayer.Flow && address.Event == DivertEvent.FlowDeleted)
                {
                    if (flows.TryGetValue(key, out var live) && live.Endpoint == endpoint && live.At <= stamp)
                    {
                        Interlocked.Exchange(ref live.Closed, stamp);
                        flows.TryRemove(new(key, live));
                        if (connects.TryGetValue(key, out var start) && start.At <= stamp)
                            connects.TryRemove(new(key, start));
                    }
                    continue;
                }
                if (address.Event != (layer == DivertLayer.Flow ? DivertEvent.FlowEstablished : DivertEvent.SocketConnect))
                    continue;
                // Reinjection of an already released direct packet can report PID 4.
                if (pid <= 4)
                    continue;
                if (table.Count >= MaxOwners)
                {
                    // A stale socket event must not end a long running session. An evicted
                    // identity can never authorize a new packet. Only this thread inserts.
                    foreach (var entry in table.OrderBy(x => x.Value.At).Take(MaxOwners / 8))
                        table.TryRemove(entry);
                }
                if (table.TryGetValue(key, out var prior))
                {
                    if (prior.At >= stamp)
                        continue;
                    if (prior.Pid != pid)
                        Record("replaced", 0);
                }
                table[key] = new(stamp, endpoint, pid);
            }
        }

        private readonly record struct Source(UdpBinding Binding, Connection? Flow, Connection? Socket);

        private async Task<Source?> Owner(Tuple4 key, long at)
        {
            long start = Stopwatch.GetTimestamp();
            if (bindings.Read(key) is not { } row || row.Bound > PacketTime(at))
                return null;
            do
            {
                flows.TryGetValue(key, out var flow);
                connects.TryGetValue(key, out var socket);
                if (flow != null && socket != null && flow.At <= at && socket.At <= at &&
                    flow.Pid == row.Pid && socket.Pid == row.Pid && Interlocked.Read(ref flow.Closed) == 0)
                    return new Source(row, flow, socket);

                // Sockets bound before the observers were opened may have no events at all.
                // Require an unambiguous binding, matching process age and repeated live read.
                if (row.Bound < observingSince && flow == null && socket == null)
                    return new Source(row, null, null);
                await Task.Delay(3, stop.Token);
            } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 100);
            return null;
        }

        private bool Current(Tuple4 key, Source source)
        {
            if (stop.IsCancellationRequested || bindings.Read(key) != source.Binding)
                return false;
            flows.TryGetValue(key, out var flow);
            connects.TryGetValue(key, out var socket);
            return ReferenceEquals(flow, source.Flow) && ReferenceEquals(socket, source.Socket) &&
                (flow == null || Interlocked.Read(ref flow.Closed) == 0);
        }

        private void ReadPackets()
        {
            byte[] data = new byte[65535], address = new byte[WinDivertAddress.Size];
            while (WinDivertRecv(udp, data, (uint)data.Length, out var size, address))
            {
                int seq = Interlocked.Increment(ref seen);
                if (tasks.Count >= MaxPending)
                {
                    Record("blocked", 0);
                    continue;
                }
                var payload = data[..(int)size];
                var meta = address.ToArray();
                var work = Task.Run(async () =>
                {
                    try
                    {
                        await ProcessQuery(payload, meta);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (Exception)
                    {
                        if (Volatile.Read(ref closing) == 0)
                            tcp.failed.TrySetResult();
                    }
                });
                tasks.TryAdd(seq, work);
                _ = work.ContinueWith(t => tasks.TryRemove(seq, out _), TaskScheduler.Default);
            }
        }

        private async Task ProcessQuery(byte[] data, byte[] meta)
        {
            var address = new WinDivertAddress(meta);
            int off = data.Length < 20 ? -1 : (data[0] & 15) * 4;
            if (off < 20 || data.Length < off + 8 || data[0] >> 4 != 4 || data[9] != 17 ||
                !address.IsDnsQuery || (DnsMessage.Word(data, 6) & 0xbfff) != 0 ||
                DnsMessage.Word(data, 2) != data.Length || DnsMessage.Word(data, off + 4) != data.Length - off)
            {
                Record("invalid", 0);
                return;
            }
            var key = Tuple4.FromPacket(data, off);
            long started = Stopwatch.GetTimestamp();
            long at = address.Timestamp;
            if (await Owner(key, at) is not { } live || !Current(key, live))
            {
                Record("unknown", 0);
                return;
            }
            var choice = tcp.Decide(new Connection(at, 0, live.Binding.Pid), key, live.Binding.Bound);
            if (choice.Action == ExperimentalAction.Direct)
            {
                if (!Current(key, live))
                {
                    Record("late", 0);
                    return;
                }
                Send(data, meta);
                Record("direct", 0);
                return;
            }
            if (choice.Action != ExperimentalAction.Proxy || choice.Context == null)
            {
                Record("blocked", 0);
                return;
            }
            Record("proxy", 0);
            var query = DnsMessage.Parse(data.AsSpan(off + 8));
            if (query == null)
            {
                Record("invalid", 0);
                return;
            }
            Record("type", query.Type);
            byte[] answer;
            try
            {
                var context = choice.Context;
                var path = route(context);
                answer = await resolver.Lookup(context.Token, path, key.Peer().Address, query, stop.Token);
                Record("answer", 0);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested && ex is HttpRequestException or IOException or
                InvalidDataException or SocketException or OperationCanceledException)
            {
                Record("failure", 0);
                answer = query.Failed();
            }
            if (stop.IsCancellationRequested || !Current(key, live))
            {
                Record("late", 0);
                return;
            }
            var frame = new byte[28 + answer.Length];
            frame[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)frame.Length);
            frame[8] = 64;
            frame[9] = 17;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(12), key.Remote);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(16), key.Local);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(20), key.Destination);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(22), key.Source);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(24), (ushort)(frame.Length - 20));
            answer.CopyTo(frame, 28);
            var inbound = address.CreateDnsReply();
            if (!WinDivertHelperCalcChecksums(frame, (uint)frame.Length, inbound.Buffer, 0) || !inbound.IsDnsReply)
                throw new IOException("inbound framing");
            Send(frame, inbound.Buffer);
            Record("time", (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        private void Send(byte[] data, byte[] meta)
        {
            if (!WinDivertSend(udp, data, (uint)data.Length, out var sent, meta) || sent != data.Length)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closing, 1) != 0)
                return;
            tcp.blocks.CapturingDns = false;
            bool clean = true;
            try
            {
                // Restore the original non-TCP blocks before the last DNS receiver goes away.
                if (installed != null)
                    tcp.ReplaceProtocolBlocks(installed);
            }
            finally
            {
                stop.Cancel();
                foreach (var o in observers)
                    clean &= WinDivertShutdown(o.Handle, 1);
                foreach (var o in observers)
                    clean &= o.Reader.Join(2500);
                try
                {
                    clean &= Task.WaitAll(tasks.Values.ToArray(), 3500);
                }
                finally
                {
                    try
                    {
                        resolver.Dispose();
                    }
                    finally
                    {
                        foreach (var o in observers)
                            clean &= WinDivertClose(o.Handle);
                        stop.Dispose();
                        tcp.Dispose();
                    }
                }
            }
            if (!clean)
                throw new IOException("incomplete DNS stop");
        }
    }
}
