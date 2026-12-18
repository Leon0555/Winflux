using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class ExperimentalRelayChecks
{
    public static async Task<int> RunAsync(bool nativeNegativeProbe = true)
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception("FAILED: " + name); passed++; Console.WriteLine("PASS " + name); }
        var proxy = new Proxy { Id = Guid.NewGuid(), Name = "loopback fixture", Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = 1 };
        var settings = new ExperimentalRelaySettings { ExplicitlyEnabled = true, Revision = 9, Upstream = proxy };
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        byte[] context = Context();
        var parsed = WfpRedirectMetadata.ParseContext(context, 9);
        Check(parsed.Destination.Equals(new IPEndPoint(IPAddress.Parse("203.0.113.7"), 443)) && parsed.AttributionProcessId == 12345 && parsed.Revision == 9, "ABI 48-byte context offsets and network-order port");

        var invalid = new List<(string, byte[])>
        {
            ("truncated", context[..47]), ("oversized", [.. context, 0]),
            ("magic", Change(context, 0, 0)), ("major", Change(context, 4, 2)), ("size", Change(context, 6, 49)),
            ("stale revision", Change(context, 8, 8)), ("zero revision", Change(context, 8, 0)),
            ("zero PID", Change(Change(context, 16, 0), 17, 0)), ("PID overflow", Change(context, 20, 1)),
            ("IPv6 unsupported", Change(context, 24, 23)), ("scope", Change(context, 28, 1)),
            ("IPv4 padding", Change(context, 47, 1)), ("zero port", Change(Change(context, 26, 0), 27, 0)),
            ("unspecified address", Change(context, 32, 0)), ("multicast", Change(context, 32, 224)),
            ("loopback target", Change(context, 32, 127))
        };
        foreach (var (name, bytes) in invalid)
        {
            try { WfpRedirectMetadata.ParseContext(bytes, 9); throw new Exception("invalid accepted: " + name); }
            catch (InvalidDataException) { Check(true, "context rejects " + name); }
        }
        try { WfpRedirectMetadata.ParseContext(context, 0); throw new Exception("zero snapshot accepted"); }
        catch (InvalidDataException) { Check(true, "context requires current positive revision"); }

        async Task Reject(FakeIo io, string name, ExperimentalRelaySettings? configuration = null, Type? failureType = null)
        {
            var pair = await PairAsync(lifetime.Token);
            using var client = pair.Client;
            var accepted = pair.Accepted;
            using var upstream = Listener();
            var selected = (configuration ?? settings) with { Upstream = proxy with { Port = Port(upstream) } };
            bool failed = false;
            try { await new ExperimentalTcpRelay(selected, io).RelayAcceptedAsync(accepted, lifetime.Token); }
            catch (Exception e) when ((failureType ?? typeof(InvalidDataException)).IsInstanceOfType(e)) { failed = true; }
            Check(failed && accepted.SafeHandle.IsClosed && !upstream.Pending(), name + ": closed without upstream connect");
        }
        await Reject(new FakeIo(context), "disabled by default", settings with { ExplicitlyEnabled = false }, typeof(InvalidOperationException));
        await Reject(new FakeIo(context) { ContextCount = 0 }, "missing context");
        await Reject(new FakeIo(context) { ContextCount = 49 }, "oversized queried context");
        await Reject(new FakeIo(Change(context, 8, 8)), "stale queried context");
        await Reject(new FakeIo(context) { RecordsCount = 0 }, "missing records");
        await Reject(new FakeIo(context) { RecordsCount = 65537 }, "oversized records");
        await Reject(new FakeIo(context) { QueryFailure = true }, "query failure", failureType: typeof(SocketException));
        await Reject(new FakeIo(context) { SetFailure = true }, "SET records failure", failureType: typeof(SocketException));
        await Reject(new FakeIo(context) { SetReturn = 1 }, "unexpected SET output");

        // Actual Windows SIO against an ordinary accepted socket must not invent metadata.
        if (nativeNegativeProbe)
        {
            var ordinary = await PairAsync(lifetime.Token);
            using (ordinary.Client)
            {
                bool refused = false;
                try { await new ExperimentalTcpRelay(settings).RelayAcceptedAsync(ordinary.Accepted, lifetime.Token); }
                catch (Exception e) when (e is SocketException or InvalidDataException) { refused = true; }
                Check(refused && ordinary.Accepted.SafeHandle.IsClosed, "real Windows SIO rejects nonredirected loopback socket (not interception evidence)");
            }
        }

        // Real SOCKS5 sockets and payload transport, but context and opaque record calls are substituted.
        using (var upstream = Listener())
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        {
            var pair = await PairAsync(deadline.Token);
            using var client = pair.Client;
            var io = new FakeIo(context);
            var relay = new ExperimentalTcpRelay(settings with { Upstream = proxy with { Port = Port(upstream) } }, io);
            byte[] payload = Enumerable.Range(0, 150000).Select(i => (byte)(i % 251)).ToArray();
            Task server = Task.Run(async () =>
            {
                using Socket peer = await upstream.AcceptSocketAsync(deadline.Token);
                using var stream = new NetworkStream(peer, ownsSocket: false);
                await SocksHandshakeAsync(stream, deadline.Token);
                Check(io.SetSocket is { Connected: true } && io.SetSocket.RemoteEndPoint is IPEndPoint ep && ep.Port == Port(upstream), "records configured on same socket used for upstream connect (simulated SET)");
                using var received = new MemoryStream(); await stream.CopyToAsync(received, deadline.Token);
                Check(received.ToArray().SequenceEqual(payload), "relay uploads 150000 bytes then propagates client half-close");
                await stream.WriteAsync(payload, deadline.Token); peer.Shutdown(SocketShutdown.Send);
            });
            Task transfer = relay.RelayAcceptedAsync(pair.Accepted, deadline.Token);
            Task app = Task.Run(async () =>
            {
                using var stream = new NetworkStream(client, ownsSocket: false);
                await stream.WriteAsync(payload, deadline.Token); client.Shutdown(SocketShutdown.Send);
                using var received = new MemoryStream(); await stream.CopyToAsync(received, deadline.Token);
                Check(received.ToArray().SequenceEqual(payload), "reverse relay response survives client half-close");
            });
            await Task.WhenAll(server, transfer, app);
            Check(io.Calls.SequenceEqual(new[] { WfpRedirectMetadata.QueryContext, WfpRedirectMetadata.QueryRecords, WfpRedirectMetadata.SetRecords }) && io.SetBeforeConnect && io.SetInput!.SequenceEqual(FakeIo.Opaque), "context/records query order and exact opaque bytes applied before connect (substitute adapter)");
            Check(pair.Accepted.SafeHandle.IsClosed && io.SetSocket!.SafeHandle.IsClosed, "successful relay disposes both sockets");
        }

        using (var upstream = Listener())
        using (var cancelSession = new CancellationTokenSource())
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        {
            var pair = await PairAsync(deadline.Token); using var client = pair.Client;
            var io = new FakeIo(context);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task server = Task.Run(async () =>
            {
                using Socket peer = await upstream.AcceptSocketAsync(deadline.Token); using var stream = new NetworkStream(peer, false);
                await SocksHandshakeAsync(stream, deadline.Token); ready.SetResult();
                bool closed;
                try { closed = await stream.ReadAsync(new byte[1], deadline.Token) == 0; }
                catch (IOException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset }) { closed = true; }
                Check(closed, "session cancellation closes upstream receive path (EOF or reset)");
            });
            Task transfer = new ExperimentalTcpRelay(settings with { Upstream = proxy with { Port = Port(upstream) } }, io).RelayAcceptedAsync(pair.Accepted, cancelSession.Token);
            await ready.Task.WaitAsync(deadline.Token); cancelSession.Cancel();
            bool cancelled = false; try { await transfer; } catch (OperationCanceledException) { cancelled = true; }
            await server;
            Check(cancelled && pair.Accepted.SafeHandle.IsClosed && io.SetSocket!.SafeHandle.IsClosed, "session revocation cancels pumps and disposes accepted/outbound sockets");
        }

        using (var upstream = Listener())
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        {
            var pair = await PairAsync(deadline.Token); using var client = pair.Client;
            var io = new FakeIo(context);
            Task server = Task.Run(async () =>
            {
                using Socket peer = await upstream.AcceptSocketAsync(deadline.Token); using var stream = new NetworkStream(peer, false);
                await ReadAsync(stream, 3, deadline.Token); // withhold method selection
                Check(await stream.ReadAsync(new byte[1], deadline.Token) == 0, "handshake timeout closes upstream socket");
            });
            bool timedOut = false;
            try { await new ExperimentalTcpRelay(settings with { Upstream = proxy with { Port = Port(upstream) }, HandshakeTimeout = TimeSpan.FromMilliseconds(150) }, io).RelayAcceptedAsync(pair.Accepted, deadline.Token); }
            catch (OperationCanceledException) { timedOut = true; }
            await server;
            Check(timedOut && pair.Accepted.SafeHandle.IsClosed && io.SetSocket!.SafeHandle.IsClosed, "SOCKS handshake timeout never falls back Direct");
        }
        Console.WriteLine($"ALL {passed} EXPERIMENTAL RELAY CHECKS PASSED; WFP success metadata is simulated; no driver interception tested.");
        return passed;
    }

    private static byte[] Change(byte[] input, int index, byte value) { var copy = input.ToArray(); copy[index] = value; return copy; }
    private static byte[] Context()
    {
        byte[] data = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0x31525241);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), 1); BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), 48);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), 9); BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16), 12345);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(24), 2); BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(26), 443);
        new byte[] { 203, 0, 113, 7 }.CopyTo(data, 32); return data;
    }
    private static TcpListener Listener() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return listener; }
    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
    private static async Task<(Socket Client, Socket Accepted)> PairAsync(CancellationToken token)
    {
        using var listener = Listener();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token); return (client, await listener.AcceptSocketAsync(token)); }
        catch { client.Dispose(); throw; }
    }
    private static async Task<byte[]> ReadAsync(Stream stream, int count, CancellationToken token) { byte[] data = new byte[count]; await stream.ReadExactlyAsync(data, token); return data; }
    private static async Task SocksHandshakeAsync(Stream stream, CancellationToken token)
    {
        if (!(await ReadAsync(stream, 3, token)).SequenceEqual(new byte[] { 5, 1, 0 })) throw new Exception("Unexpected SOCKS greeting.");
        await stream.WriteAsync(new byte[] { 5, 0 }, token);
        if (!(await ReadAsync(stream, 10, token)).SequenceEqual(new byte[] { 5, 1, 0, 1, 203, 0, 113, 7, 1, 187 })) throw new Exception("SOCKS target did not match context.");
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 1 }, token);
    }

    private sealed class FakeIo(byte[] context) : IRedirectSocketIo
    {
        public static readonly byte[] Opaque = [0xA7, 0, 0x12, 0xFF, 0x18];
        public int ContextCount { get; init; } = 48;
        public int RecordsCount { get; init; } = Opaque.Length;
        public bool QueryFailure { get; init; }
        public bool SetFailure { get; init; }
        public int SetReturn { get; init; }
        public Socket? SetSocket { get; private set; }
        public byte[]? SetInput { get; private set; }
        public bool SetBeforeConnect { get; private set; }
        public List<int> Calls { get; } = [];
        public int Query(Socket accepted, int code, byte[] output)
        {
            Calls.Add(code);
            if (QueryFailure) throw new SocketException(10022);
            if (code == WfpRedirectMetadata.QueryContext) { context.AsSpan(0, Math.Min(context.Length, output.Length)).CopyTo(output); return ContextCount; }
            if (code != WfpRedirectMetadata.QueryRecords) throw new Exception("Wrong query code.");
            Opaque.CopyTo(output, 0); return RecordsCount;
        }
        public int Set(Socket outbound, int code, byte[] input)
        {
            Calls.Add(code); SetSocket = outbound; SetInput = input.ToArray(); SetBeforeConnect = !outbound.Connected && outbound.RemoteEndPoint is null;
            if (code != WfpRedirectMetadata.SetRecords || !SetBeforeConnect) throw new Exception("SET must precede connect.");
            if (SetFailure) throw new SocketException(10022);
            return SetReturn;
        }
    }
}
