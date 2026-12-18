using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class ExperimentalHostChecks
{
    public static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label) { if (!condition) throw new Exception("FAILED: " + label); passed++; Console.WriteLine("PASS " + label); }
        var config = new ExperimentalHostConfiguration
        {
            SchemaVersion = 1, Enabled = true, OwnerSid = "S-1-5-18", Proxy = new() { Ipv4 = "127.0.0.1", Port = 1080 },
            Rules = [new() { Executable = @"C:\tests\a.exe", Action = DriverRuleAction.Proxy }, new() { Executable = @"C:\tests\b.exe", Action = DriverRuleAction.Direct }],
            Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true }
        };
        string json = JsonSerializer.Serialize(config, WireProtocol.Json);
        var parsed = ExperimentalHostConfiguration.Parse(Encoding.UTF8.GetBytes(json));
        var appId = DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\test.exe" + '\0'));
        var plan = parsed.Prepare(_ => appId);
        Check(plan.Rules.Select(r => r.Action).SequenceEqual(new[] { DriverRuleAction.Proxy, DriverRuleAction.Direct }) && plan.Upstream.Kind == ProxyKind.Socks5 && plan.Upstream.SecretId is null, "strict independent schema preserves ordered actions and no-auth SOCKS5");
        foreach (string bad in new[]
        {
            json.Replace("\"enabled\":true", "\"enabled\":false"), json.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"),
            json.Replace("\"privateBypassNotImplemented\":true", "\"privateBypassNotImplemented\":false"),
            json.Replace("\"ipv4\":\"127.0.0.1\"", "\"ipv4\":\"localhost\""), json.Replace("\"ipv4\":\"127.0.0.1\"", "\"ipv4\":\"::1\""),
            json.Replace("\"action\":\"Proxy\"", "\"action\":0"), json.Replace("\"ownerSid\":", "\"OwnerSid\":\"S-1-5-18\",\"ownerSid\":"),
            json.Replace("\"proxy\":{", "\"proxy\":{\"password\":\"fake-only\","),
            json.TrimEnd('}') + ",\"bypassPrivateNetworks\":true}", json.Replace("\"rules\":[", "\"rules\":[null,"),
            "{\"profile\":{\"name\":\"production\"}}", "{}"
        })
        {
            bool rejected = false;
            try { ExperimentalHostConfiguration.Parse(Encoding.UTF8.GetBytes(bad)); }
            catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException) { rejected = true; }
            Check(rejected, "unsupported/ambiguous experiment configuration rejected");
        }
        Check(await ExperimentalHostCli.RunAsync(["--experimental-ipv4-host"]) == 2, "CLI requires explicit complete experiment invocation");
        var realIdentity = ExperimentalHostProcessIdentity.ReadCurrent();
        using (var process = Process.GetCurrentProcess())
            Check(realIdentity.ProcessId == Environment.ProcessId && realIdentity.CreationFileTime == (ulong)process.StartTime.ToFileTimeUtc(), "actual process identity uses raw GetProcessTimes FILETIME");

        async Task FailedHost(HostControl fake, string label)
        {
            var io = new HostRedirectIo();
            var host = new ExperimentalIpv4Host(plan, () => fake, io);
            host.Start();
            bool readinessFailed = false, endedFailed = false;
            try { await host.Ready.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception e) when (e is not TimeoutException) { readinessFailed = true; }
            try { await host.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch (IOException) { endedFailed = true; }
            Check(readinessFailed && endedFailed && !host.RelayGateOpen && host.OpenSocketCount == 0 && io.SetCount == 0 && fake.Disposed, label + ": gate closed, all sockets/device cleaned (fake control)");
            Check(fake.Commands.Count(c => c == DriverCommand.Stage) <= 1 && fake.Commands.Count(c => c == DriverCommand.Activate) <= 1 && fake.Commands.Count(c => c == DriverCommand.Stop) <= 1, label + ": no mutation retries");
        }
        foreach (int call in new[] { 1, 2, 3, 4 })
            foreach (int fault in new[] { 1, 2, 3 }) // transport / operation / invalid version
                await FailedHost(new() { FailCall = call, Fault = fault }, $"startup step {call} failure mode {fault}");
        var wrongReadback = new HostControl { WrongReadback = true };
        await FailedHost(wrongReadback, "wrong actual revision readback");
        Check(!wrongReadback.Commands.Contains(DriverCommand.Stop), "mismatched revision never receives guessed Stop");
        var dirty = new HostControl { DirtyInitial = true };
        await FailedHost(dirty, "nonclean first driver state");
        Check(dirty.Commands.SequenceEqual(new[] { DriverCommand.Query }), "nonclean driver gets Query only, no policy guessing");

        // Hold final readback: before it returns, real connections are closed without SOCKS traffic.
        using (var fake = new HostControl { BlockCall = 4 })
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        using (var socks = new TcpListener(IPAddress.Loopback, 0))
        {
            socks.Start();
            var io = new HostRedirectIo();
            var host = new ExperimentalIpv4Host(plan with { Upstream = plan.Upstream with { Port = ((IPEndPoint)socks.LocalEndpoint).Port } }, () => fake, io);
            host.Start();
            try
            {
                await fake.Entered.Task.WaitAsync(deadline.Token);
                var endpoint = host.ListenerEndpoint!;
                using (var bindProbe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true })
                {
                    bool exclusive = false; try { bindProbe.Bind(endpoint); } catch (SocketException) { exclusive = true; }
                    Check(exclusive && endpoint.Address.Equals(IPAddress.Loopback) && endpoint.Port != 0, "host exclusively owns actual IPv4 loopback listener");
                }
                using (var early = new TcpClient())
                {
                    await early.ConnectAsync(endpoint, deadline.Token);
                    Check(await early.GetStream().ReadAsync(new byte[1], deadline.Token) == 0 && !host.RelayGateOpen && !socks.Pending() && io.SetCount == 0, "before final Query readback, accepted connection closes with no upstream connect");
                }
                fake.Release.Set(); await host.Ready.WaitAsync(deadline.Token);
                Task upstream = Task.Run(async () =>
                {
                    using var peer = await socks.AcceptTcpClientAsync(deadline.Token); using var stream = peer.GetStream();
                    await Handshake(stream, deadline.Token); await stream.WriteAsync(new byte[] { 90 }, deadline.Token);
                    Check(await stream.ReadAsync(new byte[1], deadline.Token) == 0, "host stop closes tracked outbound socket");
                });
                using var app = new TcpClient(); await app.ConnectAsync(endpoint, deadline.Token);
                Check(await app.GetStream().ReadAsync(new byte[1], deadline.Token) == 1 && host.RelayGateOpen && io.SetCount == 1, "only verified readback opens gate into S3 relay (substitute WFP metadata)");
                host.RequestStop();
                Check(!host.RelayGateOpen && host.OpenSocketCount == 0, "Stop immediately closes listener/accepted/outbound registry independently of control");
                await Task.WhenAll(host.Completion, upstream).WaitAsync(deadline.Token);
                byte[] stage = fake.StageRequest!;
                Check(U16(stage, 6) == 1 && U32(stage, 40) == 3 && U16(stage, 144) == endpoint.Port && U16(stage, 146) == 0 && U64(stage, 128) == realIdentity.ProcessId && U64(stage, 136) == realIdentity.CreationFileTime, "Stage carries ABI1.1 flags3 and owned PID/FILETIME/port, no dummy V6");
                Check(fake.Commands.SequenceEqual(new[] { DriverCommand.Query, DriverCommand.Stage, DriverCommand.Activate, DriverCommand.Query, DriverCommand.Stop }) && fake.Disposed, "exact lifecycle Query/Stage/Activate/Query/Stop once and device disposal");
            }
            finally { fake.Release.Set(); host.RequestStop(); try { await host.Completion.WaitAsync(deadline.Token); } catch (IOException) { } }
        }

        // Deadline while Activate is genuinely still blocked: shutdown must not take control locks.
        using (var fake = new HostControl { BlockCall = 3 })
        {
            var host = new ExperimentalIpv4Host(plan, () => fake, new HostRedirectIo(), controlDeadline: TimeSpan.FromMilliseconds(150));
            host.Start();
            try
            {
                await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                bool timedOut = false; try { await host.Ready.WaitAsync(TimeSpan.FromSeconds(3)); } catch (TimeoutException) { timedOut = true; }
                var watch = Stopwatch.StartNew(); host.RequestStop(); watch.Stop();
                Check(timedOut && host.ControlOutcomeUncertain && !host.RelayGateOpen && host.OpenSocketCount == 0 && !host.Completion.IsCompleted && !fake.Disposed && watch.Elapsed < TimeSpan.FromSeconds(1), "blocked control deadline closes sockets without releasing in-flight call/handle or claiming cancellation");
            }
            finally { fake.Release.Set(); host.RequestStop(); try { await host.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch (IOException) { } }
            Check(fake.Disposed && fake.Commands.SequenceEqual(new[] { DriverCommand.Query, DriverCommand.Stage, DriverCommand.Activate }), "released blocked fake is observed/disposed; uncertainty prevents further Query/Stop/retry");
        }

        // A blocked Stop cannot keep already-active accepted/outbound sockets alive.
        using (var fake = new HostControl { BlockCall = 5 })
        using (var socks = new TcpListener(IPAddress.Loopback, 0))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        {
            socks.Start(); var host = new ExperimentalIpv4Host(plan with { Upstream = plan.Upstream with { Port = ((IPEndPoint)socks.LocalEndpoint).Port } }, () => fake, new HostRedirectIo()); host.Start();
            try
            {
                await host.Ready.WaitAsync(deadline.Token);
                Task upstream = Task.Run(async () =>
                {
                    using var peer = await socks.AcceptTcpClientAsync(deadline.Token);
                    var stream = peer.GetStream();
                    await Handshake(stream, deadline.Token);
                    await stream.WriteAsync(new byte[] { 1 }, deadline.Token);
                    try
                    {
                        int remaining = await stream.ReadAsync(new byte[1], deadline.Token);
                        if (remaining != 0) throw new IOException("Expected connection EOF or reset after host stop.");
                    }
                    catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset }) { }
                });
                using var app = new TcpClient();
                await app.ConnectAsync(host.ListenerEndpoint!, deadline.Token);
                byte[] readyByte = new byte[1];
                await app.GetStream().ReadExactlyAsync(readyByte, deadline.Token);
                Check(readyByte[0] == 1, "loopback relay is active before blocked Stop");
                host.RequestStop(); await fake.Entered.Task.WaitAsync(deadline.Token);
                Check(host.OpenSocketCount == 0 && !host.RelayGateOpen && !host.Completion.IsCompleted && !fake.Disposed, "blocked Stop cannot prevent active connection socket shutdown");
                fake.Release.Set(); await Task.WhenAll(upstream, host.Completion).WaitAsync(deadline.Token);
            }
            finally { fake.Release.Set(); host.RequestStop(); try { await host.Completion.WaitAsync(deadline.Token); } catch (IOException) { } }
        }
        int identityReads = 0;
        var changed = new HostControl();
        var changedHost = new ExperimentalIpv4Host(plan, () => changed, new HostRedirectIo(), () => ++identityReads >= 5 ? realIdentity with { CreationFileTime = realIdentity.CreationFileTime + 1 } : realIdentity);
        changedHost.Start();
        bool identityRejected = false;
        try { await changedHost.Ready.WaitAsync(TimeSpan.FromSeconds(5)); } catch (IOException) { identityRejected = true; }
        try { await changedHost.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch (IOException) { }
        Check(identityRejected && !changedHost.RelayGateOpen && changedHost.OpenSocketCount == 0, "process identity mismatch after readback prevents gate");
        Console.WriteLine($"ALL {passed} HOST CHECKS PASSED; driver/device/control and successful WFP metadata are fakes; actual sockets are loopback only.");
        return passed;
    }

    private static ushort U16(byte[] data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
    private static ulong U64(byte[] data, int at) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(at));
    private static async Task Handshake(Stream stream, CancellationToken token)
    {
        byte[] greeting = new byte[3]; await stream.ReadExactlyAsync(greeting, token); await stream.WriteAsync(new byte[] { 5, 0 }, token);
        byte[] target = new byte[10]; await stream.ReadExactlyAsync(target, token);
        if (!target.SequenceEqual(new byte[] { 5, 1, 0, 1, 203, 0, 113, 7, 1, 187 })) throw new Exception("Incorrect context-derived target.");
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 1 }, token);
    }

    internal sealed class HostRedirectIo : IRedirectSocketIo
    {
        public int SetCount;
        public int Query(Socket accepted, int code, byte[] output)
        {
            if (code == WfpRedirectMetadata.QueryRecords) { output[0] = 42; return 1; }
            BinaryPrimitives.WriteUInt32LittleEndian(output, 0x31525241); BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6), 48); BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(16), 123); BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(24), 2);
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(26), 443); new byte[] { 203, 0, 113, 7 }.CopyTo(output, 32); return 48;
        }
        public int Set(Socket outbound, int code, byte[] input) { if (outbound.Connected || code != WfpRedirectMetadata.SetRecords || !input.SequenceEqual(new byte[] { 42 })) throw new Exception("Wrong SET order/data."); Interlocked.Increment(ref SetCount); return 0; }
    }

    internal sealed class HostControl : IExperimentalDriverTransport
    {
        private int call;
        private ulong revision, staged;
        private ExperimentalDriverState state;
        public int FailCall { get; init; }
        public int Fault { get; init; }
        public int BlockCall { get; init; }
        public bool DirtyInitial { get; init; }
        public bool WrongReadback { get; init; }
        public bool Disposed;
        public List<DriverCommand> Commands { get; } = [];
        public byte[]? StageRequest;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public DriverTransportResult Exchange(byte[] request)
        {
            int index = ++call; var command = (DriverCommand)U32(request, 12); Commands.Add(command);
            if (index == BlockCall) { Entered.TrySetResult(); Release.Wait(); }
            if (index == FailCall && Fault == 1) return new(false, 31, [], 0);
            uint status = index == FailCall && Fault == 2 ? 0xC000009Au : 0;
            if (DirtyInitial && index == 1) { revision = 4; state = ExperimentalDriverState.Stopped; }
            if (status == 0)
            {
                if (command == DriverCommand.Stage) { StageRequest = request.ToArray(); staged = U64(request, 32); state = ExperimentalDriverState.Staged; }
                if (command == DriverCommand.Activate) { revision = staged; staged = 0; state = ExperimentalDriverState.Experimental; }
                if (command == DriverCommand.Stop) { staged = 0; state = ExperimentalDriverState.Stopped; }
            }
            if (WrongReadback && index == 4) revision = 2;
            byte[] reply = new byte[72]; request.AsSpan(0, 48).CopyTo(reply);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8), 72); BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(40), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(32), revision); BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(48), status);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(52), (uint)state); BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(56), 3);
            BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(64), staged);
            if (index == FailCall && Fault == 3) reply[6] = 0; // old native1.0 must be rejected, not retried
            return new(true, 0, reply, 72);
        }
        public void Dispose() { Disposed = true; }
    }
}
