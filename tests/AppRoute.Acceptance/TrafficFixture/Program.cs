using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

// All output is JSONL. Only synthetic nonce messages are accepted and forwarded.
static class Fixture
{
    const int TimeoutSeconds = 5, Limit = 16;
    static readonly object LogLock = new();
    static void Log(string mode, string kind, object data) { lock (LogLock) Console.WriteLine(JsonSerializer.Serialize(new { timeUtc = DateTimeOffset.UtcNow, mode, kind, data })); }
    static async Task<byte[]> Read(NetworkStream s, int length, CancellationToken token) { byte[] b = new byte[length]; await s.ReadExactlyAsync(b, token); return b; }
    static async Task Write(NetworkStream s, byte[] b, CancellationToken token) => await s.WriteAsync(b, token);
    static async Task<byte[]> Line(NetworkStream s, CancellationToken token)
    {
        using var b = new MemoryStream();
        while (b.Length < 65) { byte[] c = await Read(s, 1, token); b.WriteByte(c[0]); if (c[0] == 10) return b.ToArray(); }
        throw new InvalidDataException("message_too_long");
    }
    static bool ValidNonce(string n) => n.Length == 32 && n.All(c => char.IsAsciiHexDigit(c));
    static async Task<string[]> HttpHeaders(NetworkStream stream, CancellationToken token)
    {
        const int max = 8192;
        using var buffer = new MemoryStream();
        while (buffer.Length < max)
        {
            byte c = (await Read(stream, 1, token))[0];
            if (c > 126 || (c < 32 && c is not (10 or 13))) throw new InvalidDataException("invalid_header");
            buffer.WriteByte(c);
            var bytes = buffer.GetBuffer(); int n = (int)buffer.Length;
            if (c == 10 && (n < 2 || bytes[n - 2] != 13)) throw new InvalidDataException("invalid_header");
            if (n >= 2 && bytes[n - 2] == 13 && c != 10) throw new InvalidDataException("invalid_header");
            if (n >= 4 && bytes[n - 4] == 13 && bytes[n - 3] == 10 && bytes[n - 2] == 13 && c == 10)
                return Encoding.ASCII.GetString(bytes, 0, n - 4).Split("\r\n");
        }
        throw new InvalidDataException("header_too_long");
    }
    static bool HeaderName(string name) => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));
    static IPAddress IPv4(string s) => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.Broadcast) ? ip : throw new ArgumentException("IPv4 literal required");
    static int Number(string s, int min, int max) => int.TryParse(s, out int n) && n >= min && n <= max ? n : throw new ArgumentException("number out of range");
    // Exactly one TCP connection, one bounded nonce/sequence echo at a time.
    static async Task<int> LongExchange(string[] args)
    {
        bool target = args[0] == "long-target";
        if (args.Length != (target ? 6 : 7)) throw new ArgumentException("long-target <bindIPv4> <port:0..65535> <session32hex> <lifetime:1..120> <count:2..60> | long-client <targetIPv4> <port:1..65535> <session32hex> <lifetime:1..120> <count:2..60> <intervalMs:100..5000>");
        IPAddress address = IPv4(args[1]); int port = Number(args[2], target ? 0 : 1, 65535);
        string session = args[3]; if (!ValidNonce(session)) throw new ArgumentException("session must be 32 hex characters");
        int lifetime = Number(args[4], 1, 120), count = Number(args[5], 2, 60), interval = target ? 0 : Number(args[6], 100, 5000);
        using var life = new CancellationTokenSource(TimeSpan.FromSeconds(lifetime));
        TcpListener? listener = null;
        try
        {
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            if (target)
            {
                listener = new TcpListener(address, port); listener.Server.ExclusiveAddressUse = true; listener.Start(1);
                Log(args[0], "ready", new { endpoint = listener.LocalEndpoint!.ToString(), session, count, lifetimeSeconds = lifetime });
                using var accepted = await listener.AcceptTcpClientAsync(life.Token);
                listener.Stop(); listener = null;
                return await Exchange(accepted, true);
            }
            await socket.ConnectAsync(address, port, life.Token);
            return await Exchange(socket, false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException)
        { Log(args[0], "result", new { session, ok = false, error = ex.GetType().Name }); return 1; }
        finally { listener?.Stop(); }

        async Task<int> Exchange(TcpClient socket, bool isTarget)
        {
            string connection = Guid.NewGuid().ToString("D");
            Log(args[0], "connected", new { session, connection, local = socket.Client.LocalEndPoint!.ToString(), peer = socket.Client.RemoteEndPoint!.ToString(), count });
            var stream = socket.GetStream();
            for (int sequence = 1; sequence <= count; sequence++)
            {
                if (!isTarget && sequence > 1) await Task.Delay(interval, life.Token);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(life.Token); deadline.CancelAfter(TimeSpan.FromSeconds(8));
                byte[] expected = Encoding.ASCII.GetBytes(session + sequence.ToString("x4") + "\n");
                if (!isTarget) await Write(stream, expected, deadline.Token);
                byte[] observed = await Line(stream, deadline.Token);
                if (!observed.SequenceEqual(expected)) throw new InvalidDataException("session_or_sequence_mismatch");
                if (isTarget) await Write(stream, observed, deadline.Token);
                Log(args[0], "exchange", new { session, connection, sequence, nonce = Encoding.ASCII.GetString(expected, 0, 36), ok = true });
            }
            Log(args[0], "result", new { session, connection, exchanges = count, ok = true }); return 0;
        }
    }
    static async Task<int> Main(string[] args)
    {
        string mode = args.FirstOrDefault() ?? "";
        try
        {
            if (mode is "long-target" or "long-client") return await LongExchange(args);
            int count = mode switch { "target" => 6, "socks" or "http" => 7, "client" => 6, _ => -1 };
            if (count < 0 || args.Length != count) throw new ArgumentException("target <bindIPv4> <port:0..65535> <nonce32hex> <lifetime:1..120> <connections:1..16> | socks|http <loopbackIPv4> <port:0..65535> <targetIPv4> <targetPort> <lifetime:1..120> <connections:1..16> | client <targetIPv4> <targetPort> <nonce32hex> <lifetime:1..120> <timeout:1..5>");
            var address = IPv4(args[1]); int port = Number(args[2], mode == "client" ? 1 : 0, 65535);
            bool proxy = mode is "socks" or "http";
            string nonce = proxy ? "" : args[3]; if (!proxy && !ValidNonce(nonce)) throw new ArgumentException("nonce must be 32 hex characters");
            int lifetime = Number(args[proxy ? 5 : 4], 1, 120);
            using var life = new CancellationTokenSource(TimeSpan.FromSeconds(lifetime));
            if (mode == "client")
            {
                int timeout = Number(args[5], 1, 5); using var deadline = CancellationTokenSource.CreateLinkedTokenSource(life.Token); deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
                try
                {
                    using var client = new TcpClient(AddressFamily.InterNetwork); await client.ConnectAsync(address, port, deadline.Token);
                    var stream = client.GetStream(); byte[] message = Encoding.ASCII.GetBytes(nonce + "\n"); await Write(stream, message, deadline.Token);
                    byte[] reply = await Line(stream, deadline.Token); bool ok = reply.SequenceEqual(message);
                    Log(mode, "result", new { target = $"{address}:{port}", nonce, ok }); return ok ? 0 : 1;
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException)
                { Log(mode, "result", new { target = $"{address}:{port}", nonce, ok = false, error = ex.GetType().Name, detail = ex.Message }); return 1; }
            }
            IPAddress? target = null; int targetPort = 0;
            if (proxy) { if (!IPAddress.IsLoopback(address)) throw new ArgumentException("proxy bind must be loopback"); target = IPv4(args[3]); targetPort = Number(args[4], 1, 65535); }
            int max = Number(args[proxy ? 6 : 5], 1, Limit);
            var listener = new TcpListener(address, port); listener.Server.ExclusiveAddressUse = true; listener.Start(16);
            try
            {
                Log(mode, "ready", new { endpoint = listener.LocalEndpoint!.ToString(), target = target is null ? null : $"{target}:{targetPort}", maxConnections = max, lifetimeSeconds = lifetime });
                for (int i = 0; i < max; i++)
                {
                    TcpClient socket;
                    try { socket = await listener.AcceptTcpClientAsync(life.Token); } catch (OperationCanceledException) { break; }
                    using (socket) using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(life.Token))
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds)); string peer = socket.Client.RemoteEndPoint?.ToString() ?? "unknown";
                        try
                        {
                            NetworkStream stream = socket.GetStream();
                            if (mode == "target")
                            {
                                byte[] message = await Line(stream, deadline.Token); string value = Encoding.ASCII.GetString(message).TrimEnd('\n');
                                if (!ValidNonce(value) || value != nonce || message.Length != 33) throw new InvalidDataException("nonce_mismatch");
                                await Write(stream, message, deadline.Token); Log(mode, "result", new { peer, nonce = value, ok = true });
                            }
                            else
                            {
                                IPAddress destination; int destinationPort;
                                if (mode == "socks") {
                                byte[] greeting = await Read(stream, 2, deadline.Token); if (greeting[0] != 5 || greeting[1] is 0 or > 16) throw new InvalidDataException("bad_greeting");
                                byte[] methods = await Read(stream, greeting[1], deadline.Token); if (!methods.Contains((byte)0)) { await Write(stream, [5, 255], deadline.Token); throw new InvalidDataException("no_noauth"); }
                                await Write(stream, [5, 0], deadline.Token); byte[] request = await Read(stream, 10, deadline.Token);
                                if (request[0] != 5 || request[1] != 1 || request[2] != 0 || request[3] != 1) throw new InvalidDataException("ipv4_connect_required");
                                destination = new IPAddress(request[4..8]); destinationPort = (request[8] << 8) | request[9];
                                Log(mode, "connect", new { peer, destination = $"{destination}:{destinationPort}", allowed = destination.Equals(target) && destinationPort == targetPort });
                                if (!destination.Equals(target) || destinationPort != targetPort) { await Write(stream, [5, 2, 0, 1, 0, 0, 0, 0, 0, 0], deadline.Token); throw new InvalidDataException("destination_denied"); }
                                } else {
                                    string[] lines = await HttpHeaders(stream, deadline.Token);
                                    string[] request = lines[0].Split(' ');
                                    if (request.Length != 3 || request[0] != "CONNECT" || request[2] != "HTTP/1.1") throw new InvalidDataException("connect_required");
                                    foreach (string header in lines.Skip(1)) {
                                        int colon = header.IndexOf(':');
                                        if (colon <= 0 || !HeaderName(header[..colon])) throw new InvalidDataException("invalid_header");
                                        string name = header[..colon];
                                        if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("auth_unsupported");
                                    }
                                    if (request[1] != $"{target}:{targetPort}") throw new InvalidDataException("destination_denied");
                                    destination = target!; destinationPort = targetPort;
                                    Log(mode, "connect", new { peer, destination = $"{destination}:{destinationPort}", allowed = true });
                                }
                                using var upstream = new TcpClient(AddressFamily.InterNetwork); await upstream.ConnectAsync(target!, targetPort, deadline.Token);
                                await Write(stream, mode == "socks" ? [5, 0, 0, 1, 0, 0, 0, 0, 0, 0] : Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), deadline.Token);
                                byte[] message = await Line(stream, deadline.Token); string value = Encoding.ASCII.GetString(message).TrimEnd('\n');
                                if (message.Length != 33 || !ValidNonce(value)) throw new InvalidDataException("invalid_nonce");
                                await Write(upstream.GetStream(), message, deadline.Token); byte[] reply = await Line(upstream.GetStream(), deadline.Token);
                                if (!reply.SequenceEqual(message)) throw new InvalidDataException("reply_mismatch");
                                await Write(stream, reply, deadline.Token); Log(mode, "result", new { peer, destination = $"{destination}:{destinationPort}", nonce = value, ok = true });
                            }
                        }
                        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException) { Log(mode, "result", new { peer, ok = false, error = ex.GetType().Name, detail = ex.Message }); }
                    }
                }
            }
            finally { listener.Stop(); Log(mode, "stopped", new { reason = life.IsCancellationRequested ? "lifetime" : "connection_limit" }); }
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or SocketException or OperationCanceledException) { Log(mode, "fatal", new { error = ex.GetType().Name, detail = ex.Message }); return 1; }
    }
}
