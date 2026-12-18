#if WINFLUX_ATTRIBUTED
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyDnsChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var servers = new Dictionary<IPAddress, string>
        {
            [IPAddress.Parse("119.29.29.29")] = "doh.pub",
            [IPAddress.Parse("223.5.5.5")] = "dns.alidns.com",
            [IPAddress.Parse("223.6.6.6")] = "dns.alidns.com"
        };
        check(servers.Count == ProtectedDns.Hosts.Count && servers.All(s => ProtectedDns.Hosts[s.Key] == s.Value),
            "DNS uses only the original provider's approved endpoints");
        Bindings(check);
        var query = DnsMessage.Parse(Convert.FromHexString("1234010000010000000000000777696E666C757804746573740000010001"))!;
        var bad = query.Wire.ToArray();
        bad[^3] = 255;
        check(DnsMessage.Parse(bad) == null && query.Matches(query.Failed()) && query.Failed()[3] == 130,
            "DNS unsupported question rejected, bounded failure preserves transaction");
        var endpoint = new DnsTransactions.Endpoint(Guid.NewGuid(), "doh.pub", "127.0.0.1", 8012, ExperimentalProxyKind.Socks5);
        var schedule = new DnsTransactions();
        var now = DateTimeOffset.UtcNow;
        schedule.Defer(endpoint, null, now);
        check(schedule.Deferred(endpoint, now) && !schedule.Deferred(endpoint with { Port = 8081 }, now) &&
            !schedule.Deferred(endpoint with { Kind = ExperimentalProxyKind.HttpConnect }, now) &&
            !schedule.Deferred(endpoint with { Host = "localhost" }, now) &&
            !schedule.Deferred(endpoint with { Provider = "dns.alidns.com" }, now) &&
            !schedule.Deferred(endpoint, now.AddSeconds(5)), "DNS cooldown respects edited endpoints sharing the same proxy ID");
        using var local = new TcpListener(IPAddress.Loopback, 0);
        local.Start();
        var proxy = new DailyUpstream { Id = Guid.NewGuid(), Kind = ExperimentalProxyKind.HttpConnect,
            Ipv4 = "127.0.0.1", Port = ((IPEndPoint)local.LocalEndpoint).Port, Name = "Local" };
        var route = new DailyRoute(Guid.NewGuid(), proxy, @"C:\Apps\test.exe");
        using var dns = new ProtectedDns();
        bool refused = false;
        try { await dns.Lookup(Guid.NewGuid(), route, IPAddress.Parse("192.0.2.53"), query, default); }
        catch (InvalidDataException) { refused = true; }
        check(refused && !local.Pending(), "DNS unknown server rejected before opening an upstream socket");

        foreach (var kind in new[] { ExperimentalProxyKind.HttpConnect, ExperimentalProxyKind.Socks5 })
        {
            foreach (var server in servers)
            {
                using var budget = new CancellationTokenSource(5000);
                var ct = budget.Token;
                var live = route with { Upstream = proxy with { Kind = kind } };
                Task<byte[]> result = dns.Lookup(Guid.NewGuid(), live, server.Key, query, ct);
                using var controller = await local.AcceptTcpClientAsync(ct);
                var stream = controller.GetStream();
                async Task Expect(byte[] expected)
                {
                    byte[] received = new byte[expected.Length];
                    await stream.ReadExactlyAsync(received, ct);
                    if (!received.SequenceEqual(expected)) throw new InvalidDataException("Wrong DNS tunnel target");
                }
                string host = server.Value;
                if (kind == ExperimentalProxyKind.HttpConnect)
                {
                    await Expect(Encoding.ASCII.GetBytes($"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n\r\n"));
                    await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                }
                else
                {
                    await Expect([5, 1, 0]);
                    await stream.WriteAsync(new byte[] { 5, 0 }, ct);
                    await Expect([5, 1, 0, 3, (byte)host.Length, .. Encoding.ASCII.GetBytes(host), 1, 187]);
                    await stream.WriteAsync(new byte[] { 5, 2, 0, 1 }, ct);
                }
                refused = false;
                try { await result; }
                catch (HttpRequestException) { refused = true; }
                catch (IOException) { refused = true; }
                check(refused && await stream.ReadAsync(new byte[1], ct) == 0 && !local.Pending(),
                    $"DNS {kind} contacts {host} only, no payload or retry after mock refusal ({server.Key})");
            }
        }
    }

    private static void Bindings(Action<bool, string> check)
    {
        const uint address = 0xc0000201;
        byte[] rows = new byte[328];
        BinaryPrimitives.WriteInt32LittleEndian(rows, 1);
        BinaryPrimitives.WriteUInt16BigEndian(rows.AsSpan(12), 61001);
        BinaryPrimitives.WriteInt32LittleEndian(rows.AsSpan(16), 321);
        BinaryPrimitives.WriteInt64LittleEndian(rows.AsSpan(24), 44123);
        AttributedBridge.UdpBinding? Get() => AttributedBridge.MatchUdp(rows, address, 61001);
        check(Get() is { Address: 0, Pid: 321, Bound: 44123 } &&
            AttributedBridge.MatchUdp(rows.AsSpan(0, 167), address, 61001) == null &&
            AttributedBridge.MatchUdp(rows, address, 61002) == null, "DNS UDP wildcard, truncated rows and port isolation");
        rows.AsSpan(8, 160).CopyTo(rows.AsSpan(168));
        rows[0] = 2;
        BinaryPrimitives.WriteUInt32BigEndian(rows.AsSpan(168), address);
        check(Get() == null, "DNS ambiguous simultaneous binds cannot select a route even for the same PID");
        rows[0] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(rows.AsSpan(16), 4);
        check(Get() == null, "DNS kernel reinjection does not authorize a direct connection");
    }
}
#endif
