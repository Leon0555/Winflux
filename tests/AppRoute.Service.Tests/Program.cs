using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;
using Microsoft.Data.Sqlite;

#if WINFLUX_ATTRIBUTED
if (args is ["--windivert-address-only"])
{
    WinDivertAddressChecks.Run();
    return;
}
#endif

#if ASTRYX_CHECKS
if (args is ["--proxy-login-only"]) { await ProxyLoginChecks.RunAsync(); return; }
if (args is ["--astryx-editor-only"]) { await EditorChecks.RunAsync(); return; }
if (args is ["--astryx-pair-worker"])
{
    Console.WriteLine(Environment.ProcessId);
    await Task.WhenAny(Task.Run(Console.ReadLine),Task.Delay(TimeSpan.FromSeconds(20)));
    return;
}
if (args is ["--astryx-pair-only"])
{
    try { await DailyAttributedRuntimeChecks.ProcessPairAsync(); }
    catch(Exception error) { Console.Error.WriteLine(error); Environment.ExitCode=1; }
    return;
}
#endif
if (args is ["--relay-only"]) { await ExperimentalRelayChecks.RunAsync(); return; }
if (args is ["--daily-attributed-relay-only"]) { await DailyAttributedRelayChecks.RunAsync(); return; }
if (args is ["--daily-attributed-apply-only"]) { await DailyAttributedApplyChecks.RunAsync(); return; }
if (args is ["--attributed-installation-only"]) { AttributedInstallationChecks.Run(); return; }
if (args is ["--daily-attributed-first-install-only"]) { DailyAttributedFirstInstallChecks.Run(); return; }
if (args is ["--daily-attributed-runtime-only"])
{
    try { await DailyAttributedRuntimeChecks.RunAsync(); }
    catch(Exception error) { Console.Error.WriteLine(error); Environment.ExitCode=1; }
    return;
}
if (args is ["--driver-control-only"]) { ExperimentalDriverChecks.Run(); return; }
if (args is ["--host-only"]) { await ExperimentalHostChecks.RunAsync(); return; }
if (args is ["--duration-only"]) { await ExperimentalDurationChecks.RunAsync(); return; }
if (args is ["--broker-only"]) { await ExperimentalBrokerChecks.RunAsync(); return; }
if (args is ["--owner-binding-only"]) { await ExperimentalOwnerBindingChecks.RunAsync(); return; }
if (args is ["--quiescence-only"]) { await ExperimentalQuiescenceChecks.RunAsync(); return; }
if (args is ["--disabled-quiescence-only"]) { await DisabledQuiescenceChecks.RunAsync(); return; }
if (args is ["--retired-quiescence-only"]) { await RetiredQuiescenceChecks.RunAsync(); return; }
if (args is ["--worker-startup-diagnostic-only"]) { await WorkerStartupDiagnosticChecks.RunAsync(); return; }
if (args is ["--broker-recovery-only"]) { await BrokerRecoveryChecks.RunAsync(); return; }
if (args is ["--broker-slow-only"]) { await BrokerSlowOperationChecks.RunAsync(); return; }
if (args is ["--process-trust-only"]) { await BrokerProcessTrustChecks.RunAsync(); return; }
if (args is ["--continuous-run-only"]) { await ContinuousRunChecks.RunAsync(); return; }
if (args is ["--daily-foundation-only"]) { await DailyRoutingFoundationChecks.RunAsync(); return; }
if (args is ["--daily-runtime-only"]) { await DailyRuntimeLinkChecks.RunAsync(); return; }
if (args is ["--daily-closed-config-only"]) { DailyClosedConfigurationChecks.Run(); return; }
if (args is ["--daily-startup-admission-only"]) { DailyStartupAdmissionChecks.Run(); return; }
if (args is ["--daily-maintenance-config-only"]) { DailyMaintenanceConfigurationChecks.Run(); return; }
if (args is ["--daily-closed-restore-only"]) { DailyClosedRestoreChecks.Run(); return; }
if (args is ["--daily-recovery-migration-only"]) { await DailyRecoveryMigrationChecks.RunAsync(); return; }
if (args is ["--daily-publication-identity-only"]) { await DailyPublicationIdentityChecks.RunAsync(); return; }
if (args is ["--daily-preparation-only"]) { await DailyPreparationChecks.RunAsync(); return; }
if (args is ["--daily-stop-diagnostics-only"]) { await DailyStopDiagnosticChecks.RunAsync(); return; }
if (args is ["--daily-stop-signal-only"]) { await DailyStopSignalChecks.RunAsync(); return; }
if (args is ["--daily-ready-sampling-only"]) { await DailyReadySamplingChecks.RunAsync(); return; }
if (args is ["--daily-relay-capture-only"]) { await DailyRelayCaptureChecks.RunAsync(); return; }
if (args is ["--daily-recent-connections-only"]) { await DailyRecentConnectionChecks.RunAsync(); return; }
if (args is ["--daily-recent-connections-logic-only"]) { await DailyRecentConnectionChecks.RunAsync(integration:false); return; }
if (args is ["--daily-upstream-probe-only"]) { await DailyUpstreamProbeChecks.RunAsync(); return; }
if (args is ["--daily-apply-integration-only"]) { await DailyApplyIntegrationChecks.RunAsync(); return; }
if (args is ["--daily-staged-stop-only"]) { await DailyStagedStopChecks.RunAsync(); return; }
if (args is ["--daily-expected-publication-only"]) { await DailyExpectedPublicationChecks.RunAsync(); return; }
if (args is ["--daily-publication-reclamation-only"]) { await DailyExpectedPublicationChecks.RunReclamationAsync(); return; }
if (args is ["--daily-request-capacity-only"])
{
    try { await DailyExpectedPublicationChecks.RunRequestCapacityAsync(); }
    catch(Exception error) { Console.Error.WriteLine(error); Environment.ExitCode=1; }
    return;
}
if (args is ["--daily-worker-channel-only"]) { await DailyWorkerChannelChecks.RunAsync(); return; }
if (args is ["--daily-worker-publication-only"]) { await DailyWorkerPublicationChecks.RunAsync(); return; }
if (args is ["--quiescence-trace-only"]) { await QuiescenceTraceChecks.RunAsync(); return; }
if (args is ["--http-relay-only"]) { await ExperimentalHttpChecks.RunAsync(); return; }
if (args is ["--relay-fakes-only"]) { await ExperimentalRelayChecks.RunAsync(nativeNegativeProbe: false); return; }

int passed = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception("FAILED: " + name); passed++; Console.WriteLine("PASS " + name); }
async Task Throws<T>(Func<Task> action, string name) where T : Exception
{ try { await action(); } catch (T) { Check(true, name); return; } throw new Exception("FAILED: " + name); }
using var identity = WindowsIdentity.GetCurrent();
string sid = identity.User!.Value;
string directory = Path.Combine(Path.GetTempPath(), "AppRoute-tests-" + Guid.NewGuid());
LocalSecurity.SecureDirectory(directory, sid);
string dbPath = Path.Combine(directory, "test.db");
try
{
    var store = new ConfigurationStore(dbPath);
    var service = new ControlService(store, sid);
    Profile profile = new() { Id = Guid.NewGuid(), Name = "Draft" };
    ServiceRequest Request(string operation, long? expected = null, object? payload = null) => new() { Version = new(1, 0), RequestId = Guid.NewGuid(), Operation = operation, ExpectedRevision = expected, Payload = JsonSerializer.SerializeToElement(payload, WireProtocol.Json) };
    byte[] Bytes(ServiceRequest request) => JsonSerializer.SerializeToUtf8Bytes(request, WireProtocol.Json);
    ServiceResponse Call(ServiceRequest request) => service.Handle(Bytes(request), sid);
    var initial = Call(Request(ServiceOperations.GetState));
    Check(initial.Success && initial.Payload!.Value.Deserialize<WorkspaceState>(WireProtocol.Json) is { SavedRevision: 0, Engine.Backend: BackendState.Unavailable, Engine.NetworkLock: LockState.Unavailable, Engine.ActiveRevision: 0 }, "initial unavailable state");
    Check(Call(Request(ServiceOperations.StartEngine)).Error?.Code == "unavailable", "start refuses unavailable backend");
    Check(Call(Request(ServiceOperations.StopEngine)).Error?.Code == "unavailable", "stop is readiness gated");
    Check(Call(Request(ServiceOperations.ValidateProfile, payload: new SaveProfilePayload(profile))).Success && store.Read().SavedRevision == 0, "validation has no mutation");
    var save = Request(ServiceOperations.SaveProfile, 0, new SaveProfilePayload(profile));
    Check(Call(save).Success && store.Read().SavedRevision == 1 && store.Read().Engine.ActiveRevision == 0, "save separates active revision");
    Check(Call(save).Success && store.Read().SavedRevision == 1, "persistent request replay");
    Check(Call(save with { Payload = JsonSerializer.SerializeToElement(new SaveProfilePayload(profile with { Name = "Changed" }), WireProtocol.Json) }).Error?.Code == "invalid_request", "request ID payload mismatch");
    Check(Call(Request(ServiceOperations.SaveProfile, 0, new SaveProfilePayload(profile))).Error?.Code == "revision_conflict", "stale revision conflict");
    var recovered = new ConfigurationStore(dbPath).Read();
    Check(recovered.SavedRevision == 1 && recovered.SavedProfile?.Id == profile.Id && recovered.Engine.ActiveRevision == 0, "restart recovers only saved configuration");
    Check(new ControlService(new ConfigurationStore(dbPath), sid).Handle(Bytes(save), sid).Success, "dedup survives restart");
    using (var db = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
    {
        db.Open(); using var sql = db.CreateCommand();
        sql.CommandText = "CREATE TRIGGER fail_request BEFORE INSERT ON requests BEGIN SELECT RAISE(ABORT, 'injected'); END"; sql.ExecuteNonQuery();
        Check(!Call(Request(ServiceOperations.SaveProfile, 1, new SaveProfilePayload(profile))).Success && store.Read().SavedRevision == 1, "transaction rolls back on dedup insert failure");
        sql.CommandText = "DROP TRIGGER fail_request"; sql.ExecuteNonQuery();
    }
    var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => Call(Request(ServiceOperations.SaveProfile, 1, new SaveProfilePayload(profile))))));
    Check(results.Count(r => r.Success) == 1 && results.Count(r => r.Error?.Code == "revision_conflict") == 1 && store.Read().SavedRevision == 2, "concurrent saves serialize optimistic check");
    Check(service.Handle(Bytes(Request(ServiceOperations.GetState)), "S-1-5-7").Error?.Code == "unauthorized", "authenticated SID authorization");
    Check(Call(Request(ServiceOperations.GetState) with { Version = new(1, 1) }).Error?.Code == "unsupported_version", "minor version rejected explicitly");
    string good = Encoding.UTF8.GetString(Bytes(Request(ServiceOperations.GetState)));
    foreach (var bad in new[] { good.Replace("\"operation\":", "\"OPERATION\":\"get_state\",\"operation\":"), good.TrimEnd('}') + ",\"unknown\":1}", good.Replace("\"major\":1,", ""), "[]" })
        Check(service.Handle(Encoding.UTF8.GetBytes(bad), sid).Error?.Code == "invalid_request", "strict envelope JSON");
    Check(service.Handle([0xff], sid).Error?.Code == "invalid_request", "invalid UTF8");
    var proxy = new Proxy { Id = Guid.NewGuid(), Name = "local", Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = 1 };
    var withProxy = profile with { Proxies = [proxy] };
    var numeric = Encoding.UTF8.GetString(Bytes(Request(ServiceOperations.ValidateProfile, payload: new SaveProfilePayload(withProxy)))).Replace("\"Socks5\"", "0");
    Check(service.Handle(Encoding.UTF8.GetBytes(numeric), sid).Error?.Code == "invalid_request", "numeric enum rejected");
    Check(!Call(Request(ServiceOperations.ValidateProfile, payload: new SaveProfilePayload(profile with { Rules = [new Rule { Id = Guid.NewGuid(), Name = "bad", MatchKind = MatchKind.Executable, MatchValue = @"C:\apps\..\test.exe", Action = RuleAction.Direct }] }))).Success, "noncanonical executable rejected");
    Check(!Call(Request(ServiceOperations.ValidateProfile, payload: new SaveProfilePayload(withProxy with { Proxies = [proxy with { Host = "host\r\ninjected" }] }))).Success, "host injection rejected");
    foreach (uint length in new uint[] { 0, WireProtocol.MaximumFrame + 1, uint.MaxValue })
    {
        byte[] header = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(header, length);
        await Throws<InvalidDataException>(async () => await WireProtocol.ReadFrameAsync(new MemoryStream(header), default), "bounded frame length");
    }
    await Throws<EndOfStreamException>(async () => await WireProtocol.ReadFrameAsync(new MemoryStream([5, 0, 0, 0, 1]), default), "truncated frame");

    // Exercise actual Windows pipe, impersonation and framing using only the current owner.
    using (var cancellation = new CancellationTokenSource())
    {
        var host = new LocalPipeHost(service, sid);
        Task server = host.RunAsync(cancellation.Token);
        using var client = new NamedPipeClientStream(".", host.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await client.ConnectAsync(3000);
        byte[] body = Bytes(Request(ServiceOperations.GetState)); byte[] header = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)body.Length);
        await client.WriteAsync(header); await client.WriteAsync(body); await client.FlushAsync();
        using var deadline = new CancellationTokenSource(5000);
        var reply = JsonSerializer.Deserialize<ServiceResponse>(await WireProtocol.ReadFrameAsync(client, deadline.Token), WireProtocol.Json);
        Check(reply is { Success: true, ActiveRevision: 0 }, "live pipe current caller SID and response");
        client.Dispose();
        foreach (uint badLength in new uint[] { 0, WireProtocol.MaximumFrame + 1, uint.MaxValue, 10 })
        {
            using (var malformed = new NamedPipeClientStream(".", host.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                await malformed.ConnectAsync(3000);
                byte[] badHeader = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(badHeader, badLength);
                await malformed.WriteAsync(badHeader);
                if (badLength == 10) await malformed.WriteAsync(new byte[] { 123, 34 }); // body truncated by disposal
                await malformed.FlushAsync();
            }
            using var survivor = new NamedPipeClientStream(".", host.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await survivor.ConnectAsync(3000);
            await survivor.WriteAsync(header); await survivor.WriteAsync(body); await survivor.FlushAsync();
            using var recoveryDeadline = new CancellationTokenSource(5000);
            var recoveredReply = JsonSerializer.Deserialize<ServiceResponse>(await WireProtocol.ReadFrameAsync(survivor, recoveryDeadline.Token), WireProtocol.Json);
            Check(recoveredReply is { Success: true, ActiveRevision: 0 }, $"live pipe survives malformed/truncated length {badLength}");
        }
        cancellation.Cancel(); try { await server; } catch (OperationCanceledException) { }
    }

    async Task Fixture(ProxyKind kind, Func<Stream, Task> serve, Func<Proxy, Task> connect)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var endpoint = proxy with { Kind = kind, Port = ((IPEndPoint)listener.LocalEndpoint).Port };
        using var timeout = new CancellationTokenSource(10000);
        Task server = Task.Run(async () => { using var peer = await listener.AcceptTcpClientAsync(timeout.Token); await serve(peer.GetStream()); });
        try
        {
            Exception? clientFailure = null;
            try { await connect(endpoint); } catch (Exception e) { clientFailure = e; }
            try { await server; }
            catch (Exception serverFailure) when (clientFailure is not null) { throw new AggregateException(clientFailure, serverFailure); }
            if (clientFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(clientFailure).Throw();
        }
        finally { listener.Stop(); timeout.Cancel(); }
    }
    async Task<byte[]> Read(Stream stream, int length) { byte[] b = new byte[length]; await stream.ReadExactlyAsync(b); return b; }
    async Task<string> ReadHeader(Stream stream)
    {
        var bytes = new List<byte>();
        while (bytes.Count < 16384) { bytes.Add((await Read(stream, 1))[0]); if (bytes.Count >= 4 && bytes.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 })) return Encoding.ASCII.GetString(bytes.ToArray()); }
        throw new Exception("header too large");
    }
    await Fixture(ProxyKind.HttpConnect, async stream =>
    {
        string header = await ReadHeader(stream);
        Check(header.StartsWith("CONNECT [::1]:443 HTTP/1.1\r\n") && header.Contains("Proxy-Authorization: Basic dXNlcjpwYXNz\r\n"), "HTTP IPv6 authority and ephemeral auth");
        foreach (byte b in Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nX-Test: yes\r\n\r\nZ")) await stream.WriteAsync(new[] { b });
    }, async endpoint => { await using var tunnel = await UpstreamConnector.ConnectAsync(endpoint, "::1", 443, new("user", "pass"), TimeSpan.FromSeconds(3)); Check((await Read(tunnel.Stream, 1))[0] == 'Z', "HTTP short reads preserve tunnel bytes"); });
    await Fixture(ProxyKind.Socks5, async stream =>
    {
        Check((await Read(stream, 3)).SequenceEqual(new byte[] { 5, 1, 2 }), "SOCKS requires configured authentication");
        await stream.WriteAsync(new byte[] { 5 }); await stream.WriteAsync(new byte[] { 2 });
        Check((await Read(stream, 11)).SequenceEqual(new byte[] { 1, 4, 117, 115, 101, 114, 4, 112, 97, 115, 115 }), "SOCKS ephemeral auth encoding");
        await stream.WriteAsync(new byte[] { 1, 0 });
        byte[] prefix = await Read(stream, 5); Check(prefix.SequenceEqual(new byte[] { 5, 1, 0, 3, 12 }), "SOCKS remote hostname encoding");
        Check(Encoding.ASCII.GetString(await Read(stream, 12)) == "example.test", "SOCKS destination hostname");
        await Read(stream, 2);
        foreach (byte b in new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 1, 2, 90 }) await stream.WriteAsync(new[] { b });
    }, async endpoint => { await using var tunnel = await UpstreamConnector.ConnectAsync(endpoint, "example.test", 443, new("user", "pass"), TimeSpan.FromSeconds(3)); Check((await Read(tunnel.Stream, 1))[0] == 90, "SOCKS short reads preserve tunnel bytes"); });
    await Fixture(ProxyKind.HttpConnect, async stream => { await ReadHeader(stream); await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 407 Rejected\r\n\r\n")); }, endpoint => Throws<IOException>(async () => await UpstreamConnector.ConnectAsync(endpoint, "example.test", 80, null, TimeSpan.FromSeconds(2)), "HTTP proxy rejection"));
    await Fixture(ProxyKind.HttpConnect, async stream => { await ReadHeader(stream); await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nX: " + new string('a', 17000))); }, endpoint => Throws<IOException>(async () => await UpstreamConnector.ConnectAsync(endpoint, "example.test", 80, null, TimeSpan.FromSeconds(2)), "HTTP bounded response"));
    await Fixture(ProxyKind.Socks5, async stream => { await Read(stream, 3); await stream.WriteAsync(new byte[] { 5 }); }, endpoint => Throws<EndOfStreamException>(async () => await UpstreamConnector.ConnectAsync(endpoint, "example.test", 80, null, TimeSpan.FromSeconds(2)), "SOCKS truncated response"));
    await Fixture(ProxyKind.Socks5, async stream => { await Read(stream, 3); await Task.Delay(300); }, endpoint => Throws<OperationCanceledException>(async () => await UpstreamConnector.ConnectAsync(endpoint, "example.test", 80, null, TimeSpan.FromMilliseconds(100)), "connector timeout"));
    using (var cancelled = new CancellationTokenSource()) { cancelled.Cancel(); await Throws<OperationCanceledException>(async () => await UpstreamConnector.ConnectAsync(proxy, "example.test", 80, null, TimeSpan.FromSeconds(2), cancelled.Token), "connector cancellation"); }
    using var rsa = RSA.Create(2048);
    var certRequest = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var names = new SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Loopback);
    certRequest.CertificateExtensions.Add(names.Build());
    certRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    certRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
    certRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
    using var generated = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
    // Schannel needs a native key container, whereas CreateSelfSigned's key may be ephemeral.
    // Loading a temporary user key does not add a certificate to any certificate/trust store.
    byte[] pfx = generated.Export(X509ContentType.Pkcs12, "fixture-only");
    using var cert = X509CertificateLoader.LoadPkcs12(pfx, "fixture-only", X509KeyStorageFlags.UserKeySet);
    CryptographicOperations.ZeroMemory(pfx);
    Check(cert.HasPrivateKey, "TLS fixture certificate has native private key");
    bool certificateObserved = false;
    bool untrustedRootObserved = false;
    async Task TlsServer(Stream stream)
    {
        using var tls = new SslStream(stream);
        using var handshakeDeadline = new CancellationTokenSource(5000);
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, handshakeDeadline.Token);
            // TLS 1.3 server completion can precede client certificate validation.
            // Observe the client's later alert/close and require that no CONNECT request arrived.
            Console.WriteLine("TLS fixture server handshake completed; observing client rejection/close.");
            byte[] applicationByte = new byte[1];
            int received = await tls.ReadAsync(applicationByte, handshakeDeadline.Token);
            if (received != 0) throw new Exception("TLS fixture received application data despite certificate rejection.");
            Console.WriteLine("TLS fixture server observed EOF without CONNECT data.");
        }
        catch (Exception e) when (e is IOException or AuthenticationException)
        {
            // Observe the server task and expose its cause; a client EOF alone never passes this test.
            Console.WriteLine($"TLS fixture server observed {e.GetType().Name}: {e.Message}; inner={e.InnerException?.GetType().Name}: {e.InnerException?.Message}");
        }
    }
    await Fixture(ProxyKind.HttpsConnect, TlsServer, async endpoint =>
    {
        using var tcp = new TcpClient(); await tcp.ConnectAsync(endpoint.Host, endpoint.Port);
        using var tls = new SslStream(tcp.GetStream(), false, (_, remote, chain, errors) =>
        {
            certificateObserved = remote is not null && remote.GetCertHashString(HashAlgorithmName.SHA256) == cert.GetCertHashString(HashAlgorithmName.SHA256);
            untrustedRootObserved = errors == SslPolicyErrors.RemoteCertificateChainErrors && chain is not null && chain.ChainStatus.Any(s => s.Status.HasFlag(X509ChainStatusFlags.UntrustedRoot));
            return errors == SslPolicyErrors.None; // observation only; never accepts an invalid certificate
        });
        using var deadline = new CancellationTokenSource(5000);
        await Throws<AuthenticationException>(() => tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = endpoint.Host, CertificateRevocationCheckMode = X509RevocationMode.Online }, deadline.Token), "TLS diagnostic client rejects presented certificate");
    });
    Check(certificateObserved && untrustedRootObserved, "TLS reached certificate validation with matching SAN and untrusted root");
    await Fixture(ProxyKind.HttpsConnect, TlsServer, endpoint => Throws<AuthenticationException>(async () => await UpstreamConnector.ConnectAsync(endpoint, "example.test", 443, null, TimeSpan.FromSeconds(3)), "HTTPS rejects untrusted certificate by default"));
    passed += await ExperimentalRelayChecks.RunAsync();
    passed += ExperimentalDriverChecks.Run();
    passed += await ExperimentalHostChecks.RunAsync();
    passed += await ExperimentalDurationChecks.RunAsync();
    passed += await ExperimentalBrokerChecks.RunAsync();
    passed += await ExperimentalHttpChecks.RunAsync();
    Console.WriteLine($"ALL {passed} CHECKS PASSED (control plane and local fixture handshakes only; no interception).");
}
finally { Directory.Delete(directory, recursive: true); }
