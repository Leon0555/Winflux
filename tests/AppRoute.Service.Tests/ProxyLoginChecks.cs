#if ASTRYX_CHECKS
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Desktop;
using AppRoute.Service;

internal static class ProxyLoginChecks
{
    const string Owner = "S-1-5-21-101-202-303-1001";
    const string Login = "fake-user-模拟";
    const string Secret = "test-only-口令:! +? ";
    const string Host = "127.0.0.1";
    static readonly string Basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(Login + ":" + Secret));

    static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }
    static void Pass(string name) => Console.WriteLine("PASS " + name);
    static void NoClear(ReadOnlySpan<byte> bytes)
    {
        foreach (var s in new[] { "fake-user-", "test-only-", Basic })
            Require(bytes.IndexOf(Encoding.UTF8.GetBytes(s)) < 0 && bytes.IndexOf(Encoding.Unicode.GetBytes(s)) < 0, "Clear credential data found.");
    }
    static byte[] Request(string op, object data) => RoutingStore.Bytes(new ExperimentalRequest {
        Version = new(3, 0), Operation = op, RequestId = Guid.NewGuid(),
        Payload = JsonSerializer.SerializeToElement(data, RoutingStore.Json)
    });

    internal static async Task RunAsync()
    {
        var root = Path.GetFullPath(Path.Combine("tests", "AppRoute.Service.Tests", ".scratch"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "login-" + Guid.NewGuid() + ".db");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var id = Guid.NewGuid();
        var input = new DailyProtectLoginPayload(id, ExperimentalProxyKind.HttpConnect, Host, port, Login, Secret);
        var store = RoutingStore.CreateOffline(file, Owner);
        var probe = new UpstreamProbe(DailyUpstreamProbeChecks.ReadMarker);
        var broker = new RoutingBroker(Owner, store, probe: probe);
        var map = new PendingLogins();
        var editor = new ServiceEditor(new RoutingClient(new EditorChecks.Transport(broker)), map);
        try
        {
            Require((await broker.HandleAsync(Request("protect_login", input), Owner + "0")).Error?.Code == "unauthorized", "Owner required.");
            foreach (var invalid in new[] {
                input with { Username = "a:b" }, input with { Username = " " }, input with { Password = "" },
                input with { Username = new string('界', 86) }, input with { Password = "test\nbad" },
                input with { Id = Guid.Empty }, input with { Port = 65536 }, input with { Address = "https://bad" }
            })
                Require(!(await broker.HandleAsync(Request("protect_login", invalid), Owner)).Success, "Invalid credential accepted.");
            var transient = Request("protect_login", input);
            var result = await broker.HandleAsync(transient, Owner);
            Require(result.Success && transient.All(b => b == 0), "Protection frame cleared.");
            NoClear(RoutingStore.Bytes(result));
            Require(DailyRoutingValidation.ValidLogin(input with { Kind = ExperimentalProxyKind.Socks5, Username = "a:b" }), "SOCKS allows colon.");
            Require(!input.ToString().Contains(Login) && !new ProxyCredentials(Login, Secret).ToString().Contains(Secret), "Diagnostic redaction.");
            Pass("Only the owner can seal credentials, invalid endpoints, controls, oversized UTF-8 and malformed Basic rejected");
            var rule = new ServiceSnapshot.Rule(Guid.NewGuid().ToString(), Environment.ProcessPath!, id.ToString(), true);
            var command = new ServiceEditor.Login(id, "HTTP", Host, port.ToString(), Login, Secret);
            Task<ServiceEditor.Result> Protect(ServiceEditor.Login entry) =>
                editor.Execute(new("daily.protect", Guid.NewGuid(), "0", login: entry));
            var staged = await Protect(command);
            Require(staged is { status: "protected", auth.Length: 64 } && store.Read().SavedRevision == 0, "Staging must not save.");
            var proxy = new ServiceSnapshot.Proxy(id.ToString(), "Test", "HTTP", Host, port.ToString(), staged.auth);
            Task<ServiceEditor.Result> Save(int revision, ServiceSnapshot.Proxy p) =>
                editor.Execute(new("daily.save", Guid.NewGuid(), revision.ToString(), new([p], [rule]), true));
            Require((await Save(0, proxy)).revision == "1", "Authenticated configuration save.");
            map.Clear();
            var state = new RoutingStore(file, Owner).Read();
            var config = state.SavedConfiguration!;
            var saved = config.Upstreams.Single();
            Require(ProxyCredentialProtection.Open(saved) == new ProxyCredentials(Login, Secret), "Decrypt after reopen.");
            var web = RoutingStore.Bytes(ServiceSnapshot.Project(state, null));
            NoClear(web);
            Require(!Encoding.UTF8.GetString(web).Contains("dp1.") && Encoding.UTF8.GetString(web).Contains(staged.auth!), "Web only received reference.");
            NoClear(RoutingStore.Bytes(state));
            var sealedBytes = Convert.FromBase64String(saved.ProtectedLogin![4..]);
            sealedBytes[^1] ^= 1;
            foreach (var wrong in new[] { saved with { Id = Guid.NewGuid() }, saved with { Port = port == 65535 ? 443 : port + 1 },
                saved with { Ipv4 = "127.0.0.2" }, saved with { Kind = ExperimentalProxyKind.Socks5 },
                saved with { ProtectedLogin = "dp1." + Convert.ToBase64String(sealedBytes) } })
            {
                try { _ = ProxyCredentialProtection.Open(wrong); throw new InvalidOperationException("Misbound credentials decrypted."); }
                catch (InvalidDataException) { }
                var change = new DailySavePayload(1, config with { Upstreams = [wrong] });
                Require(!(await broker.HandleAsync(Request("save", change), Owner)).Success && store.Read().SavedRevision == 1,
                    "Invalid credential binding changed profile.");
            }
            Require((await Save(1, proxy with { auth = new string('0', 64) })).status == "invalid", "Unrecognized references rejected.");
            Require((await Save(1, proxy with { name = "Renamed" })).revision == "2" &&
                store.Read().SavedConfiguration!.Upstreams.Single().ProtectedLogin == saved.ProtectedLogin, "Retain on rename.");
            Pass("DPAPI round trip, tamper and endpoint binding, rename, encrypted-only persistence and redacted WebView state");
            await CheckWire(listener, saved, editor, probe);
            var next = await Protect(command with { password = Secret + "2" });
            Require(next.auth != staged.auth && (await Save(2, proxy with { auth = next.auth })).revision == "3" &&
                ProxyCredentialProtection.Open(store.Read().SavedConfiguration!.Upstreams.Single())!.Password == Secret + "2", "Password rotation.");
            map.Clear();
            Require((await Save(3, proxy with { auth = null })).revision == "4" &&
                store.Read().SavedConfiguration!.Upstreams.Single().ProtectedLogin == null, "Explicit removal.");
            foreach (var current in Directory.EnumerateFiles(root, Path.GetFileName(file) + "*"))
                NoClear(File.ReadAllBytes(current));
            Pass("Rotation, removal and no clear username, password or Basic token in SQLite files");
        }
        finally
        {
            await broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(file + suffix)) File.Delete(file + suffix);
        }
    }

    static async Task Expect(Stream stream, byte[] bytes, CancellationToken ct)
    {
        var found = new byte[bytes.Length];
        await stream.ReadExactlyAsync(found, ct);
        Require(found.SequenceEqual(bytes), "Proxy wire mismatch.");
    }
    static async Task ServeHttp(Stream stream, string target, bool reject, CancellationToken ct)
    {
        await Expect(stream, Encoding.ASCII.GetBytes("CONNECT " + target + " HTTP/1.1\r\nHost: " + target +
            "\r\nProxy-Authorization: Basic " + Basic + "\r\n\r\n"), ct);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reject ? "HTTP/1.1 407 Authentication Required\r\n\r\n" : "HTTP/1.1 200 OK\r\n\r\nM"), ct);
    }
    static async Task CheckWire(TcpListener listener, DailyUpstream http, ServiceEditor editor, UpstreamProbe probe)
    {
        var source = new DailyProtectLoginPayload(http.Id, http.Kind, http.Ipv4, http.Port, Login, Secret);
        DailyUpstream As(ExperimentalProxyKind kind) => http with {
            Kind = kind, ProtectedLogin = ProxyCredentialProtection.Seal(source with { Kind = kind }).Blob
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        foreach (var reject in new[] { false, true })
        {
            var result = editor.Execute(new("daily.test", Guid.NewGuid(), "2", proxyId: http.Id));
            using var socket = await listener.AcceptTcpClientAsync(ct);
            await ServeHttp(socket.GetStream(), "example.com:443", reject, ct);
            Require((await result).status == (reject ? "authFailed" : "passed"), "HTTP editor response.");
        }
        Pass("HTTP CONNECT Basic bytes and saved UI probe, explicit 407 feedback");
        var socks = As(ExperimentalProxyKind.Socks5);
        foreach (var mode in new[] { "accept", "reject", "downgrade" })
        {
            var result = probe.TestAsync(socks, 2);
            using var socket = await listener.AcceptTcpClientAsync(ct);
            var stream = socket.GetStream();
            await Expect(stream, [5, 1, 2], ct);
            if (mode == "downgrade") await stream.WriteAsync(new byte[] { 5, 0 }, ct);
            else
            {
                await stream.WriteAsync(new byte[] { 5, 2 }, ct);
                byte[] user = Encoding.UTF8.GetBytes(Login), password = Encoding.UTF8.GetBytes(Secret);
                await Expect(stream, [1, (byte)user.Length, ..user, (byte)password.Length, ..password], ct);
                if (mode == "reject") await stream.WriteAsync(new byte[] { 1, 1 }, ct);
                else
                {
                    await stream.WriteAsync(new byte[] { 1, 0 }, ct);
                    await Expect(stream, [5, 1, 0, 3, 11, .."example.com"u8, 1, 187], ct);
                    await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0, 77 }, ct);
                }
            }
            var probeResult = await result;
            Require(DailyRoutingValidation.IsValidTestResult(probeResult) && (mode == "accept"
                ? probeResult.Outcome == DailyTestOutcome.Succeeded
                : probeResult.ReasonCode == "probe_auth_failed"), "SOCKS authentication policy.");
        }
        Pass("SOCKS5 method negotiation, UTF-8 credentials and rejection without anonymous fallback");
#if WINFLUX_ATTRIBUTED
        using (var dns = new ProtectedDns())
        {
            var query = DnsMessage.Parse(Convert.FromHexString("1234010000010000000000000777696E666C757804746573740000010001"))!;
            var route = new DailyRoute(Guid.NewGuid(), http, Environment.ProcessPath!);
            var answer = dns.Lookup(Guid.NewGuid(), route, IPAddress.Parse("119.29.29.29"), query, ct);
            using var socket = await listener.AcceptTcpClientAsync(ct);
            await ServeHttp(socket.GetStream(), "doh.pub:443", true, ct);
            try { await answer; throw new InvalidOperationException("DNS accepted 407."); }
            catch (Exception error) when (error is HttpRequestException or IOException) { }
        }
        Pass("Protected DNS CONNECT sends credentials to selected proxy and fails closed on 407");
#endif
        await CheckTls(listener, As(ExperimentalProxyKind.HttpsConnect), probe, ct);
    }

    static async Task CheckTls(TcpListener listener, DailyUpstream https, UpstreamProbe probe, CancellationToken ct)
    {
        using var key = RSA.Create(2048);
        var now = DateTimeOffset.UtcNow;
        var ca = new CertificateRequest("CN=Winflux ephemeral fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var root = ca.CreateSelfSigned(now.AddMinutes(-2), now.AddHours(1));
        using var leafKey = RSA.Create(2048);
        var leaf = new CertificateRequest("CN=localhost", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        leaf.CertificateExtensions.Add(san.Build());
        leaf.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        using var signed = leaf.Create(root, now.AddMinutes(-1), now.AddMinutes(30), RandomNumberGenerator.GetBytes(16));
        // Schannel requires a native key container. Dispose its transient handle after both connections.
        using var generated = signed.CopyWithPrivateKey(leafKey);
        var pfx = generated.Export(X509ContentType.Pfx, "fixture-only");
        using var serverCert = X509CertificateLoader.LoadPkcs12(pfx, "fixture-only", X509KeyStorageFlags.UserKeySet);
        CryptographicOperations.ZeroMemory(pfx);
        async Task Serve(bool trusted)
        {
            using var socket = await listener.AcceptTcpClientAsync(ct);
            await using var tls = new SslStream(socket.GetStream());
            if (trusted)
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = serverCert }, ct);
                await ServeHttp(tls, "example.com:443", false, ct);
                Require(await tls.ReadAsync(new byte[1], ct) == 0, "TLS close_notify.");
                return;
            }
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = serverCert }, ct);
                Require(await tls.ReadAsync(new byte[1], ct) == 0, "Credentials sent before trust established.");
            }
            catch (Exception error) when (error is AuthenticationException or IOException) { }
        }

        var rejected = Serve(false);
        var failed = await probe.TestAsync(https, 3);
        await rejected;
        Require(failed.ReasonCode == "proxy_tls_failed" && DailyRoutingValidation.IsValidTestResult(failed),
            "Untrusted TLS proxy must fail before CONNECT: " + failed.ReasonCode);
        Pass("Production HTTPS probe rejects an untrusted certificate before sending any login");
        // This client alone trusts the ephemeral test CA. No certificate store writes,
        // no certificate callback or injectable test trust in the production connector.
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var accepted = Serve(true);
        await client.ConnectAsync(IPAddress.Loopback, https.Port, ct);
        await using var ssl = new SslStream(client.GetStream());
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
            TargetHost = "localhost",
            CertificateChainPolicy = new X509ChainPolicy {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { root }, RevocationMode = X509RevocationMode.NoCheck
            }
        }, ct);
        await using var tunnel = new UpstreamTunnel(client, ssl);
        await UpstreamConnector.HttpAsync(ssl, "example.com", 443, ProxyCredentialProtection.Open(https), ct);
        await DailyUpstreamProbeChecks.ReadMarker(ssl, ct);
        await tunnel.CompleteWritesAsync(ct);
        await accepted;
        Pass("TLS loopback CONNECT with Basic, data and close_notify using test-only in-memory trust");
    }
}
#endif
