using System.Net;
using System.Net.Sockets;
using System.Text;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class ExperimentalHttpChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string name) { if (!condition) throw new Exception("FAILED: " + name); Interlocked.Increment(ref passed); Console.WriteLine("PASS " + name); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        var proxy = new Proxy { Id = Guid.NewGuid(), Name = "HTTP loopback only", Kind = ProxyKind.HttpConnect, Host = "127.0.0.1", Port = 1 };
        var settings = new ExperimentalRelaySettings { ExplicitlyEnabled = true, Revision = 1, Upstream = proxy };
        var appId = DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe" + '\0'));
        var config = new ExperimentalConfiguration
        {
            SchemaVersion = ExperimentalProtocol.SchemaVersion,
            Proxy = new() { Kind = ExperimentalProxyKind.HttpConnect, Ipv4 = "127.0.0.1", Port = 1080 },
            Rules = [new() { Executable = @"C:\tests\fixture.exe", Action = ExperimentalAction.Proxy }],
            Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true }
        };
        foreach (var kind in new[] { ExperimentalProxyKind.HttpConnect, ExperimentalProxyKind.Socks5 })
        {
            var mapped = ManagedExperimentalWorker.ToPlan(config with { Proxy = config.Proxy with { Kind = kind } }, "S-1-5-18", _ => appId);
            Check(mapped.Upstream.Kind == (kind == ExperimentalProxyKind.HttpConnect ? ProxyKind.HttpConnect : ProxyKind.Socks5) && mapped.Upstream.SecretId is null, "managed worker explicitly maps " + kind);
        }
        try { ManagedExperimentalWorker.ToPlan(config with { Proxy = config.Proxy with { Kind = (ExperimentalProxyKind)99 } }, "S-1-5-18", _ => throw new Exception("resolver must not run")); throw new Exception("bad kind accepted"); }
        catch (InvalidDataException) { Check(true, "invalid managed kind rejected before identity resolver"); }

        // Real HTTP server and payload sockets, with substitute redirect metadata/control only.
        foreach (bool fragmented in new[] { false, true })
        using (var upstream = Listener())
        {
            var pair = await Pair(token); using var app = pair.Client;
            var io = new ExperimentalHostChecks.HostRedirectIo(); Socket? outbound = null; int connects = 0;
            byte[] payload = Enumerable.Range(0, 150000).Select(i => (byte)(i % 251)).ToArray();
            Task server = Task.Run(async () =>
            {
                using var peer = await upstream.AcceptSocketAsync(token); using var stream = new NetworkStream(peer, false);
                string request = await Header(stream, token);
                Check(request == "CONNECT 203.0.113.7:443 HTTP/1.1\r\nHost: 203.0.113.7:443\r\n\r\n", "exact context IPv4 CONNECT authority; no credentials");
                Check(io.SetCount == 1 && outbound?.RemoteEndPoint is IPEndPoint ep && ep.Port == Port(upstream), "HTTP uses the same tracked socket after fake records SET before connect");
                byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\nX-Fixture: ok\r\n\r\nZ");
                if (fragmented) { foreach (byte b in response) await stream.WriteAsync(new byte[] { b }, token); }
                else await stream.WriteAsync(response, token);
                using var received = new MemoryStream(); await stream.CopyToAsync(received, token);
                Check(received.ToArray().SequenceEqual(payload), "HTTP upload 150000 bytes and client half-close");
                await stream.WriteAsync(payload, token); peer.Shutdown(SocketShutdown.Send);
            });
            Task relay = new ExperimentalTcpRelay(settings with { Upstream = proxy with { Port = Port(upstream) } }, io, socket => { outbound = socket; connects++; }).RelayAcceptedAsync(pair.Accepted, token);
            using var appStream = new NetworkStream(app, false);
            await appStream.WriteAsync(payload, token); app.Shutdown(SocketShutdown.Send);
            using var received = new MemoryStream(); await appStream.CopyToAsync(received, token);
            await Task.WhenAll(server, relay);
            Check(received.ToArray().SequenceEqual(new byte[] { 90 }.Concat(payload)), "HTTP header boundary preserves tunnel bytes and reverse response after half-close");
            Check(connects == 1 && !upstream.Pending() && pair.Accepted.SafeHandle.IsClosed && outbound!.SafeHandle.IsClosed, "successful HTTP session owns/disposes exactly one upstream socket");
        }

        foreach (string response in new[] {
            "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic\r\n\r\n",
            "HTTP/1.1 503 Unavailable\r\n\r\n", "HTTP/1.1 199 Not final\r\n\r\n",
            "SOCKS/1.1 200 OK\r\n\r\n", "HTTP/1.1 200 OK\r\nBad Header\r\n\r\n",
            "HTTP/1.1 200 OK\nX: y\r\n\r\n", "HTTP/1.1 200 OK\r\nX: " + new string('a', 16400),
            "HTTP/1.1 200 OK\r\n" })
        using (var upstream = Listener())
        {
            var pair = await Pair(token); using var app = pair.Client;
            Socket? outbound = null; int connects = 0;
            Task server = Task.Run(async () =>
            {
                using var peer = await upstream.AcceptSocketAsync(token); using var stream = new NetworkStream(peer, false);
                await Header(stream, token);
                try { await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token); peer.Shutdown(SocketShutdown.Send); }
                catch (IOException) { } catch (SocketException) { }
            });
            bool failed = false;
            try { await new ExperimentalTcpRelay(settings with { Upstream = proxy with { Port = Port(upstream) } }, new ExperimentalHostChecks.HostRedirectIo(), s => { outbound = s; connects++; }).RelayAcceptedAsync(pair.Accepted, token); }
            catch (IOException) { failed = true; }
            await server;
            Check(failed && connects == 1 && !upstream.Pending() && pair.Accepted.SafeHandle.IsClosed && outbound!.SafeHandle.IsClosed, "refused/malformed/oversize/truncated HTTP fails closed without retry or Direct");
            Check(await app.ReceiveAsync(new byte[1], SocketFlags.None, token) == 0, "HTTP failure returns no proxy header or synthetic tunnel bytes to app");
        }

        using (var upstream = Listener())
        {
            var pair = await Pair(token); using var app = pair.Client; Socket? outbound = null;
            Task server = Task.Run(async () =>
            {
                using var peer = await upstream.AcceptSocketAsync(token); using var stream = new NetworkStream(peer, false);
                await Header(stream, token); // Deliberately withhold the CONNECT response.
                Check(await stream.ReadAsync(new byte[1], token) == 0, "HTTP handshake deadline closes waiting upstream socket");
            });
            bool timedOut = false;
            try { await new ExperimentalTcpRelay(settings with { Upstream = proxy with { Port = Port(upstream) }, HandshakeTimeout = TimeSpan.FromMilliseconds(150) }, new ExperimentalHostChecks.HostRedirectIo(), s => outbound = s).RelayAcceptedAsync(pair.Accepted, token); }
            catch (OperationCanceledException) { timedOut = true; }
            await server;
            Check(timedOut && !token.IsCancellationRequested && !upstream.Pending() && pair.Accepted.SafeHandle.IsClosed && outbound!.SafeHandle.IsClosed, "HTTP handshake timeout fails closed independently of session cancellation");
        }

        // Explicit cancellation both before handshake completion and after pumps have started.
        foreach (bool handshakeComplete in new[] { false, true })
        using (var upstream = Listener())
        using (var stop = new CancellationTokenSource())
        {
            var pair = await Pair(token); using var app = pair.Client; Socket? outbound = null;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task server = Task.Run(async () =>
            {
                using var peer = await upstream.AcceptSocketAsync(token); using var stream = new NetworkStream(peer, false);
                await Header(stream, token);
                if (handshakeComplete) await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\nZ"u8.ToArray(), token);
                ready.SetResult();
                Check(await stream.ReadAsync(new byte[1], token) == 0, "HTTP cancellation closes upstream receive path");
            });
            Task relay = new ExperimentalTcpRelay(settings with { Upstream = proxy with { Port = Port(upstream) } }, new ExperimentalHostChecks.HostRedirectIo(), s => outbound = s).RelayAcceptedAsync(pair.Accepted, stop.Token);
            await ready.Task.WaitAsync(token);
            if (handshakeComplete) Check(await app.ReceiveAsync(new byte[1], SocketFlags.None, token) == 1, "HTTP cancellation test reaches active tunnel");
            stop.Cancel(); bool cancelled = false;
            try { await relay; } catch (OperationCanceledException) { cancelled = true; }
            await server;
            Check(cancelled && pair.Accepted.SafeHandle.IsClosed && outbound!.SafeHandle.IsClosed, "HTTP cancellation revokes handshake/pumps and disposes both sockets");
        }

        foreach (var invalid in new[] { proxy with { Kind = ProxyKind.HttpsConnect }, proxy with { SecretId = "fixture-only" } })
        using (var upstream = Listener())
        {
            var pair = await Pair(token); using var app = pair.Client; int connects = 0;
            var io = new ExperimentalHostChecks.HostRedirectIo();
            try { await new ExperimentalTcpRelay(settings with { Upstream = invalid with { Port = Port(upstream) } }, io, _ => connects++).RelayAcceptedAsync(pair.Accepted, token); throw new Exception("invalid proxy accepted"); }
            catch (NotSupportedException) { Check(connects == 0 && io.SetCount == 0 && !upstream.Pending() && pair.Accepted.SafeHandle.IsClosed, "experimental TLS/auth rejected before records/connect"); }
        }

        using (var upstream = Listener())
        using (var control = new ExperimentalHostChecks.HostControl { BlockCall = 4 })
        {
            var plan = ManagedExperimentalWorker.ToPlan(config with { Proxy = config.Proxy with { Port = Port(upstream) } }, "S-1-5-18", _ => appId);
            var io = new ExperimentalHostChecks.HostRedirectIo();
            var host = new ExperimentalIpv4Host(plan, () => control, io, () => new(123, 456)); host.Start();
            try
            {
                await control.Entered.Task.WaitAsync(token);
                using (var early = new TcpClient())
                {
                    await early.ConnectAsync(host.ListenerEndpoint!, token);
                    Check(await early.GetStream().ReadAsync(new byte[1], token) == 0 && !upstream.Pending() && !host.RelayGateOpen, "HTTP host gate closes early connections before native readback (fake)");
                }
                control.Release.Set(); await host.Ready.WaitAsync(token);
                Task server = Task.Run(async () =>
                {
                    using var peer = await upstream.AcceptTcpClientAsync(token); var stream = peer.GetStream();
                    Check((await Header(stream, token)).StartsWith("CONNECT 203.0.113.7:443 HTTP/1.1\r\n"), "managed HTTP plan reaches HTTP handshake in host");
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\nZ"u8.ToArray(), token);
                    Check(await stream.ReadAsync(new byte[1], token) == 0, "HTTP host Stop closes active tunnel");
                });
                using var app = new TcpClient(); await app.ConnectAsync(host.ListenerEndpoint!, token);
                Check(await app.GetStream().ReadAsync(new byte[1], token) == 1 && host.RelayGateOpen && io.SetCount == 1, "HTTP host forwards only after Query/Stage/Activate/Query");
                host.RequestStop(); await Task.WhenAll(host.Completion, server).WaitAsync(token);
                Check(!host.RelayGateOpen && host.OpenSocketCount == 0 && control.Disposed && control.Commands.SequenceEqual(new[] { DriverCommand.Query, DriverCommand.Stage, DriverCommand.Activate, DriverCommand.Query, DriverCommand.Stop }), "HTTP host exact lifecycle/Stop/socket cleanup with fake driver");
            }
            finally { control.Release.Set(); host.RequestStop(); await host.Completion.WaitAsync(token); }
        }
        Console.WriteLine($"ALL {passed} HTTP EXPERIMENT CHECKS PASSED; actual loopback TCP only; driver/WFP/process identity substituted.");
        return passed;
    }
    private static TcpListener Listener() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return listener; }
    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
    private static async Task<(Socket Client, Socket Accepted)> Pair(CancellationToken token)
    {
        using var listener = Listener(); var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token); return (client, await listener.AcceptSocketAsync(token)); }
        catch { client.Dispose(); throw; }
    }
    private static async Task<string> Header(Stream stream, CancellationToken token)
    {
        var bytes = new List<byte>(); byte[] one = new byte[1];
        while (bytes.Count < 16384)
        {
            await stream.ReadExactlyAsync(one, token); bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 })) return Encoding.ASCII.GetString(bytes.ToArray());
        }
        throw new IOException("Fixture header bound");
    }
}
