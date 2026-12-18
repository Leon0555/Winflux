using System.Security.AccessControl;
using System.IO;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Desktop;
internal static class ExperimentalChecks
{
    sealed class Fake(string mode) : IExperimentalTransport
    {
        public Task<byte[]> Exchange(byte[] request)
        {
            var req = ExperimentalProtocol.Parse<ExperimentalRequest>(request);
            if (ExperimentalValidation.Validate(req).Count != 0) throw new Exception("invalid request");
            if (mode == "duplicate") return Task.FromResult(Encoding.UTF8.GetBytes("{\"version\":{\"major\":" + ExperimentalProtocol.Major + ",\"minor\":" + ExperimentalProtocol.Minor + "},\"requestId\":\"" + req.RequestId + "\",\"success\":true,\"success\":true,\"payload\":{},\"error\":null}"));
            var state = new ExperimentalState { State = mode == "badstate" ? ExperimentalRunState.Running : ExperimentalRunState.Idle, SavedRevision = 0 };
            var response = new ExperimentalResponse { Version = mode == "oldversion" ? new(1, 0) : new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor), RequestId = mode == "wrongid" ? Guid.NewGuid() : req.RequestId, Success = true, Payload = JsonSerializer.SerializeToElement(state, ExperimentalProtocol.CreateJsonOptions()) };
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(response, ExperimentalProtocol.CreateJsonOptions()));
        }
    }
    sealed class Evidence : IDisposable { public void Dispose() { } }
    sealed class FakeStream(byte[] response) : Stream
    {
        readonly MemoryStream input = new(response); public int Written;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { } public override int Read(byte[] b, int o, int c) => input.Read(b, o, c);
        public override int Read(Span<byte> b) => input.Read(b); public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken t = default) => input.ReadAsync(b, t);
        public override void Write(byte[] b, int o, int c) => Written += c; public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken t = default) { Written += b.Length; return ValueTask.CompletedTask; }
        public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
    }
    static void FrameChecks()
    {
        var stream = new FakeStream(new byte[] { 1, 0, 0, 0, 42 }); bool rejected = false;
        try { ExperimentalPipeTransport.ExchangeFramed(stream, [1], () => throw new InvalidOperationException("untrusted"), _ => { }, CancellationToken.None).GetAwaiter().GetResult(); } catch (InvalidOperationException) { rejected = true; }
        if (!rejected || stream.Written != 0) throw new Exception("untrusted server received data");
        var valid = new FakeStream(new byte[] { 1, 0, 0, 0, 42 }); bool checkedAfter = false;
        var result = ExperimentalPipeTransport.ExchangeFramed(valid, [7], () => new Evidence(), _ => checkedAfter = true, CancellationToken.None).GetAwaiter().GetResult();
        if (!checkedAfter || result.Length != 1 || result[0] != 42 || valid.Written != 5) throw new Exception("frame failure");
        rejected = false; try { ExperimentalPipeTransport.ExchangeFramed(new FakeStream([0, 0, 16, 0]), [7], () => new Evidence(), _ => { }, CancellationToken.None).GetAwaiter().GetResult(); } catch (Exception) { rejected = true; } if (!rejected) throw new Exception("oversized or truncated frame accepted");
        rejected = false; try { ExperimentalPipeTransport.ExchangeFramed(new FakeStream([1, 0, 0, 0, 42]), [7], () => new Evidence(), _ => throw new InvalidOperationException("changed identity"), CancellationToken.None).GetAwaiter().GetResult(); } catch (InvalidOperationException) { rejected = true; } if (!rejected) throw new Exception("changed identity accepted");
    }
    internal sealed class PageFake : IExperimentalTransport
    {
        public bool FailRefresh, FailMutation, RejectMutation, WrongStopAck; public int Mutations, Reads; public ExperimentalRunState State = ExperimentalRunState.Idle; public ExperimentalConfiguration? Saved; public long Revision = 1; public string? Reason; public Guid? UnknownRun; public ExperimentalStopPayload? LastStop; public ExperimentalStartPayload? LastStart; public JsonValueKind? LastDurationWireKind;
        readonly Guid run = Guid.NewGuid();
        public Task<byte[]> Exchange(byte[] request)
        {
            var req = ExperimentalProtocol.Parse<ExperimentalRequest>(request);
            if (req.Operation == ExperimentalProtocol.GetState) Reads++;
            if (req.Operation == ExperimentalProtocol.GetState && FailRefresh) throw new IOException("simulated refresh failure");
            if (req.Operation != ExperimentalProtocol.GetState) { Mutations++; if (FailMutation) throw new IOException("simulated unknown outcome"); }
            if (req.Operation == ExperimentalProtocol.Stop) LastStop = ExperimentalProtocol.Parse<ExperimentalStopPayload>(Encoding.UTF8.GetBytes(req.Payload.GetRawText()));
            if (req.Operation == ExperimentalProtocol.Start) { LastStart = ExperimentalProtocol.Parse<ExperimentalStartPayload>(Encoding.UTF8.GetBytes(req.Payload.GetRawText())); LastDurationWireKind = req.Payload.GetProperty("durationSeconds").ValueKind; }
            if (req.Operation != ExperimentalProtocol.GetState && RejectMutation)
            {
                var rejected = new ExperimentalResponse { Version = new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor), RequestId = req.RequestId, Success = false, Error = new("invalid_request", "旧服务不支持恢复。", false) };
                return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(rejected, ExperimentalProtocol.CreateJsonOptions()));
            }
            var configuration = new ExperimentalConfiguration { SchemaVersion = ExperimentalProtocol.SchemaVersion, Proxy = new() { Kind = ExperimentalProxyKind.Socks5, Ipv4 = "127.0.0.1", Port = 1080 }, Rules = [new() { Executable = @"C:\QA\fixture.exe", Action = ExperimentalAction.Direct }], Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true } };
            if (req.Operation == ExperimentalProtocol.Save) Saved = ExperimentalProtocol.Parse<ExperimentalSavePayload>(Encoding.UTF8.GetBytes(req.Payload.GetRawText())).Configuration;
            object payload = req.Operation switch {
                ExperimentalProtocol.GetState => new ExperimentalState { State = State, SavedRevision = Revision, SavedConfiguration = Saved ?? configuration, ReasonCode = Reason, RunId = State is ExperimentalRunState.Running or ExperimentalRunState.Starting or ExperimentalRunState.Stopping ? run : State == ExperimentalRunState.Unknown ? UnknownRun : null, AppliedSavedRevision = State is ExperimentalRunState.Running or ExperimentalRunState.Starting or ExperimentalRunState.Stopping || UnknownRun is not null ? 1 : null, ObservedNativeRevision = State == ExperimentalRunState.Running ? 1 : null },
                ExperimentalProtocol.Save => new ExperimentalSaveResult(2),
                _ => new ExperimentalAccepted(req.Operation == ExperimentalProtocol.Stop && LastStop?.RunId is { } requested && !WrongStopAck ? requested : run)
            };
            var response = new ExperimentalResponse { Version = new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor), RequestId = req.RequestId, Success = true, Payload = JsonSerializer.SerializeToElement(payload, ExperimentalProtocol.CreateJsonOptions()) };
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(response, ExperimentalProtocol.CreateJsonOptions()));
        }
    }
    sealed class DelayedRead(PageFake inner) : IExperimentalTransport
    {
        public bool Delay; public TaskCompletionSource<byte[]>? Pending; public byte[]? Reply;
        public Task<byte[]> Exchange(byte[] request)
        {
            var req = ExperimentalProtocol.Parse<ExperimentalRequest>(request);
            var result = inner.Exchange(request);
            if (Delay && req.Operation == ExperimentalProtocol.GetState) { Delay = false; Reply = result.GetAwaiter().GetResult(); Pending = new(); return Pending.Task; }
            return result;
        }
        public void Complete() => Pending!.SetResult(Reply!);
    }
    static void PageChecks()
    {
        static void Run(Task task) => task.GetAwaiter().GetResult();
        bool[] yes = [true, true, true, true, true];
        foreach (var initial in new[] { ExperimentalRunState.Idle, ExperimentalRunState.Running })
        {
            var fake = new PageFake { State = initial }; var page = new ExperimentalPage(new ExperimentalClient(fake), () => BrokerAvailability.Running);
            Run(page.Refresh()); page.TestEdit("192.0.2.10", "1080", yes);
            if (!page.TestStatus.Contains("有未保存编辑")) throw new Exception("dirty indicator delayed");
            fake.FailRefresh = true; Run(page.Refresh()); Run(page.Save()); Run(page.Start()); Run(page.Stop());
            if (fake.Mutations != 0 || page.TestAddress != "192.0.2.10") throw new Exception("failed refresh retained authority or lost draft");
            fake.FailRefresh = false; Run(page.Refresh()); Run(page.Save());
            if (fake.Mutations != 1 || page.TestAddress != "192.0.2.10") throw new Exception("known refresh did not restore save or retained draft");
        }
        var unknownConfig = new ExperimentalConfiguration { SchemaVersion = ExperimentalProtocol.SchemaVersion, Proxy = new() { Kind = ExperimentalProxyKind.HttpConnect, Ipv4 = "192.0.2.88", Port = 7890 }, Rules = [new() { Executable = @"C:\QA\first.exe", Action = ExperimentalAction.Proxy }, new() { Executable = @"C:\QA\second.exe", Action = ExperimentalAction.Block }], Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true } };
        var unknownFake = new PageFake { State = ExperimentalRunState.Unknown, Saved = unknownConfig };
        var unknown = new ExperimentalPage(new ExperimentalClient(unknownFake), () => BrokerAvailability.Running); Run(unknown.Refresh());
        var observedRules = unknown.TestRules;
        if (unknown.TestKind != ExperimentalProxyKind.HttpConnect || unknown.TestAddress != "192.0.2.88" || unknown.TestPort != "7890" || observedRules.Length != 2 || observedRules[0] != (@"C:\QA\first.exe", ExperimentalAction.Proxy) || observedRules[1] != (@"C:\QA\second.exe", ExperimentalAction.Block) || unknown.TestSaveEnabled || !unknown.TestStartEnabled || !unknown.TestStopEnabled || !unknown.TestStatus.Contains("显示的是已保存配置，实际运行状态仍未知")) throw new Exception("unknown saved configuration not displayed safely");
        Run(unknown.Save()); if (unknownFake.Mutations != 0) throw new Exception("unknown save sent");
        unknown.TestEdit("192.0.2.20", "1081", yes); Run(unknown.Refresh()); if (unknown.TestAddress != "192.0.2.20" || unknown.TestPort != "1081" || !unknown.TestStatus.Contains("有未保存编辑")) throw new Exception("unknown refresh overwrote draft");
        Run(unknown.Start()); if (unknownFake.Mutations != 1 || unknownFake.LastStart?.ExpectedSavedRevision != 1 || unknown.TestAddress != "192.0.2.20" || !unknown.TestStatus.Contains("已接受") || !unknown.TestStatus.Contains("有未保存编辑")) throw new Exception("unknown start did not use saved revision or preserve draft");
        var nullStopFake = new PageFake { State = ExperimentalRunState.Unknown, Saved = unknownConfig }; var nullStop = new ExperimentalPage(new ExperimentalClient(nullStopFake), () => BrokerAvailability.Running); Run(nullStop.Refresh()); Run(nullStop.Stop());
        if (nullStopFake.Mutations != 1 || nullStopFake.LastStop is null || nullStopFake.LastStop.RunId is not null || !nullStop.TestStatus.Contains("尚不能认定已停止")) throw new Exception("null run stop invalid");
        var runId = Guid.NewGuid(); var idStopFake = new PageFake { State = ExperimentalRunState.Unknown, Saved = unknownConfig, UnknownRun = runId }; var idStop = new ExperimentalPage(new ExperimentalClient(idStopFake), () => BrokerAvailability.Running); Run(idStop.Refresh()); Run(idStop.Stop());
        if (idStopFake.LastStop?.RunId != runId || !idStop.TestStatus.Contains("已接受")) throw new Exception("known run stop invalid");
        var mismatchFake = new PageFake { State = ExperimentalRunState.Unknown, Saved = unknownConfig, UnknownRun = Guid.NewGuid(), WrongStopAck = true }; var mismatch = new ExperimentalPage(new ExperimentalClient(mismatchFake), () => BrokerAvailability.Running); Run(mismatch.Refresh()); Run(mismatch.Stop()); Run(mismatch.Stop());
        if (mismatchFake.Mutations != 1 || mismatch.TestStopEnabled || !mismatch.TestStatus.Contains("请刷新")) throw new Exception("mismatched stop acknowledgement accepted");
        var oldFake = new PageFake { State = ExperimentalRunState.Unknown, Saved = unknownConfig, RejectMutation = true }; var oldPage = new ExperimentalPage(new ExperimentalClient(oldFake), () => BrokerAvailability.Running); Run(oldPage.Refresh()); Run(oldPage.Stop()); Run(oldPage.Stop());
        if (oldFake.Mutations != 1 || oldPage.TestStopEnabled) throw new Exception("failed request repeated without refresh");
        oldFake.RejectMutation = false; Run(oldPage.Refresh()); if (!oldPage.TestStopEnabled) throw new Exception("refresh did not enable recovery retry"); Run(oldPage.Stop()); if (oldFake.Mutations != 2) throw new Exception("recovery retry absent");
        var invalidFake = new PageFake(); var invalid = new ExperimentalPage(new ExperimentalClient(invalidFake), () => BrokerAvailability.Running); Run(invalid.Refresh());
        invalid.TestEdit("bad", "1080", yes); Run(invalid.Save()); invalid.TestEdit("192.0.2.10", "65536", yes); Run(invalid.Save());
        for (int i = 0; i < 5; i++) { var a = (bool[])yes.Clone(); a[i] = false; invalid.TestEdit("192.0.2.10", "1080", a); Run(invalid.Save()); }
        if (invalidFake.Mutations != 0) throw new Exception("invalid configuration sent");
        invalid.TestEdit("192.0.2.10", "1080", yes); invalidFake.FailMutation = true; Run(invalid.Save());
        invalidFake.FailMutation = false; Run(invalid.Refresh()); Run(invalid.Save()); Run(invalid.Start()); Run(invalid.Stop());
        if (invalidFake.Mutations != 1 || invalid.TestAddress != "192.0.2.10") throw new Exception("unknown mutation lost quarantine or draft");
        foreach (var kind in Enum.GetValues<ExperimentalProxyKind>())
        {
            var fake = new PageFake(); var edit = new ExperimentalPage(new ExperimentalClient(fake), () => BrokerAvailability.Running); Run(edit.Refresh()); edit.TestKind = kind; Run(edit.Save());
            if (fake.Mutations != 1 || fake.Saved?.Proxy.Kind != kind) throw new Exception("proxy kind not saved");
            var read = new ExperimentalPage(new ExperimentalClient(fake), () => BrokerAvailability.Running); Run(read.Refresh()); if (read.TestKind != kind) throw new Exception("proxy kind not restored");
        }
        var modeFake = new PageFake(); var mode = new ExperimentalPage(new ExperimentalClient(modeFake), () => BrokerAvailability.Running); Run(mode.Refresh());
        if (mode.TestContinuous || !mode.TestDurationEnabled || mode.TestDuration != "120" || mode.TestContinuousName != "持续运行（手动停止）") throw new Exception("default mode invalid");
        Run(mode.Start()); if (modeFake.LastStart?.DurationSeconds != 120 || modeFake.LastDurationWireKind != JsonValueKind.Number) throw new Exception("default duration not sent");
        Run(mode.Refresh()); mode.TestDuration = "37"; mode.TestContinuous = true;
        if (mode.TestDurationEnabled || mode.TestDuration != "37" || mode.TestStatus.Contains("有未保存编辑")) throw new Exception("continuous mode modified draft or duration");
        Run(mode.Start()); if (modeFake.LastStart is null || modeFake.LastStart.DurationSeconds is not null || modeFake.LastDurationWireKind != JsonValueKind.Null) throw new Exception("continuous duration not explicit null");
        Run(mode.Refresh()); mode.TestContinuous = false; if (!mode.TestDurationEnabled || mode.TestDuration != "37") throw new Exception("timed mode not restored");
        Run(mode.Start()); if (modeFake.LastStart?.DurationSeconds != 37 || modeFake.LastDurationWireKind != JsonValueKind.Number) throw new Exception("timed duration not restored");
        Run(mode.Refresh()); mode.TestDuration = "601"; int beforeInvalid = modeFake.Mutations; Run(mode.Start()); if (modeFake.Mutations != beforeInvalid) throw new Exception("invalid duration sent");
        foreach (var pair in new[] { ("preparing", "准备"), ("driver_load_pending", "加载驱动"), ("worker_launch_pending", "启动工作进程"), ("worker_authorize_pending", "授权工作进程"), ("worker_observation_pending", "等待策略"), ("driver_unload_pending", "卸载驱动"), ("recovery_verifying_local", "核查"), ("worker_outcome_unknown", "未确认"), ("recovery_driver_ownership_unproven", "未完成") })
            if (!ExperimentalPage.PhaseLabel(pair.Item1).Contains(pair.Item2)) throw new Exception("phase label invalid");
        if (ExperimentalPage.PhaseLabel("recovery_verified_stopped") != "已核查并停止" || ExperimentalPage.PhaseLabel("recovery_verified_starting") != "正在启动新一轮") throw new Exception("verified recovery label invalid");
        foreach (string phase in new[] { "driver_load", "driver_unload", "worker_launch", "worker_authorize", "worker_observation" })
            if (!ExperimentalPage.PhaseLabel(phase + "_failed").Contains("失败") || !ExperimentalPage.PhaseLabel(phase + "_slow").Contains("耗时较长") || !ExperimentalPage.PhaseLabel(phase + "_completed").Contains("已完成")) throw new Exception("specific phase outcome invalid");
        var preparingFake = new PageFake { State = ExperimentalRunState.Starting, Reason = "driver_load_pending" }; var preparing = new ExperimentalPage(new ExperimentalClient(preparingFake), () => BrokerAvailability.Running); Run(preparing.Refresh());
        if (!preparing.TestStatus.Contains("正在加载驱动") || preparing.TestStatus.Contains("已生效")) throw new Exception("starting state claimed active");
        var monitorFake = new PageFake { State = ExperimentalRunState.Running, Revision = 2, Reason = "experimental_readback" };
        var monitor = new ExperimentalPage(new ExperimentalClient(monitorFake), () => BrokerAvailability.Running); Run(monitor.Refresh());
        if (!monitor.TestAutomationIds.SequenceEqual(new[] { "WinfluxRoutingStatus", "WinfluxProxyIpv4", "WinfluxDurationSeconds" }) || !monitor.TestStatus.Contains("规则修订 1 已生效") || !monitor.TestStatus.Contains("下次启动") || !monitor.TestStatus.Contains("运行 ")) throw new Exception("running observation invalid");
        var originalRuleControl = monitor.TestFirstRuleControl; Run(monitor.TestAutoRefresh());
        if (originalRuleControl is null || !ReferenceEquals(originalRuleControl, monitor.TestFirstRuleControl)) throw new Exception("same revision rebuilt controls");
        monitorFake.FailRefresh = true; Run(monitor.TestAutoRefresh()); monitorFake.FailRefresh = false; Run(monitor.TestAutoRefresh());
        if (ReferenceEquals(originalRuleControl, monitor.TestFirstRuleControl)) throw new Exception("offline did not invalidate displayed revision");
        monitor.TestEdit("192.0.2.44", "1080", yes); monitorFake.State = ExperimentalRunState.Stopped; monitorFake.Reason = "normal_worker_exit_driver_stopped"; Run(monitor.TestAutoRefresh());
        if (monitor.TestAddress != "192.0.2.44" || !monitor.TestStatus.Contains("已停止") || monitor.TestStatus.Contains("已生效") || !monitor.TestStatus.Contains("有未保存编辑")) throw new Exception("automatic stop or draft invalid");
        monitorFake.FailRefresh = true; Run(monitor.TestAutoRefresh()); if (monitor.TestMutationsEnabled || monitor.TestAddress != "192.0.2.44" || !monitor.TestStatus.Contains("不可用")) throw new Exception("automatic offline invalid");
        var raceFake = new PageFake(); var delayed = new DelayedRead(raceFake); var race = new ExperimentalPage(new ExperimentalClient(delayed), () => BrokerAvailability.Running); Run(race.Refresh());
        delayed.Delay = true; Task older = race.TestAutoRefresh(); Run(race.Start()); delayed.Complete(); Run(older);
        if (!race.TestStatus.Contains("启动请求已接受") || race.TestMutationsEnabled || raceFake.Mutations != 1) throw new Exception("stale read overwrote accepted start");
        var retryFake = new PageFake { State = ExperimentalRunState.Unknown, FailMutation = true }; var retry = new ExperimentalPage(new ExperimentalClient(retryFake), () => BrokerAvailability.Running); Run(retry.Refresh()); Run(retry.Stop()); retryFake.FailMutation = false; Run(retry.TestAutoRefresh());
        if (retry.TestStopEnabled || !retry.TestStatus.Contains("手动刷新")) throw new Exception("automatic read cleared manual recovery gate");
        var startFake = new PageFake(); var start = new ExperimentalPage(new ExperimentalClient(startFake), () => BrokerAvailability.Running); Run(start.Refresh()); startFake.FailRefresh = true; Run(start.Refresh()); Run(start.Start());
        startFake.FailRefresh = false; Run(start.Refresh()); Run(start.Start()); if (startFake.Mutations != 1) throw new Exception("start did not recover after refresh");
        var stopFake = new PageFake { State = ExperimentalRunState.Running }; var stop = new ExperimentalPage(new ExperimentalClient(stopFake), () => BrokerAvailability.Running); Run(stop.Refresh()); stopFake.FailRefresh = true; Run(stop.Refresh()); Run(stop.Stop());
        stopFake.FailRefresh = false; Run(stop.Refresh()); Run(stop.Stop()); if (stopFake.Mutations != 1) throw new Exception("stop did not recover after refresh");
    }
    static void ProbeChecks()
    {
        if (ExperimentalProbe.CreateRealClient().TransportType != typeof(ExperimentalPipeTransport)) throw new Exception("probe not real transport");
        var fake = new PageFake(); int factories = 0;
        ExperimentalClient Client() { factories++; return new ExperimentalClient(fake); }
        ProbeIdentity Normal() => new("S-1-5-21-1-2-3-1001", false);
        static byte[] Config() => JsonSerializer.SerializeToUtf8Bytes(new ExperimentalConfiguration { SchemaVersion = ExperimentalProtocol.SchemaVersion, Proxy = new() { Kind = ExperimentalProxyKind.HttpConnect, Ipv4 = "127.0.0.1", Port = 1080 }, Rules = [new() { Executable = @"C:\QA\fixture.exe", Action = ExperimentalAction.Direct }], Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true } }, ExperimentalProtocol.CreateJsonOptions());
        (int code, string text) Call(string[] args, byte[] input, Func<ProbeIdentity> identity)
        {
            using var read = new MemoryStream(input); using var output = new MemoryStream();
            int code = ExperimentalProbe.Run(args, read, output, identity, Client).GetAwaiter().GetResult(); return (code, Encoding.UTF8.GetString(output.ToArray()));
        }
        foreach (var args in new[] { new[] { "--experimental-client-probe", "start" }, new[] { "--experimental-client-probe", "stop" }, new[] { "--experimental-client-probe", "get_state", "extra" }, new[] { "--experimental-client-probe", "save", "-1" }, new[] { "--experimental-client-probe", "save", "1", "extra" } }) if (Call(args, [], Normal).code == 0) throw new Exception("invalid arguments accepted");
        if (Call(["--experimental-client-probe", "get_state"], [], () => new("S-1-5-18", false)).code == 0 || Call(["--experimental-client-probe", "get_state"], [], () => new("S-1-5-21-1", true)).code == 0 || Call(["--experimental-client-probe", "get_state"], [], () => throw new Exception()).code == 0) throw new Exception("identity accepted");
        if (Call(["--experimental-client-probe", "save", "1"], Encoding.UTF8.GetBytes("{}"), Normal).code == 0 || Call(["--experimental-client-probe", "save", "1"], new byte[ExperimentalProtocol.MaximumFrameBytes + 1], Normal).code == 0 || factories != 0 || fake.Mutations != 0) throw new Exception("bad input sent");
        var readState = Call(["--experimental-client-probe", "get_state"], [255], Normal);
        if (readState.code != 0 || !readState.text.Contains("\"isElevated\":false") || factories != 1) throw new Exception("get failed");
        var save = Call(["--experimental-client-probe", "save", "1"], Config(), Normal);
        if (save.code != 0 || fake.Mutations != 1 || fake.Saved?.Proxy.Kind != ExperimentalProxyKind.HttpConnect) throw new Exception("save failed");
    }
    public static int Run()
    {
        try
        {
            FrameChecks();
            PageChecks();
            DailyChecks.Run();
            ProbeChecks();
            const string root = @"C:\Program Files\WinfluxExperimental";
            if (!WindowsBrokerInspector.IsExpectedInstallation(root, root + @"\AppRoute.Service.exe", root + @"\owner-config.json") ||
                WindowsBrokerInspector.IsExpectedInstallation(root, @"C:\Users\user\WinfluxExperimental\AppRoute.Service.exe", root + @"\owner-config.json") ||
                WindowsBrokerInspector.IsExpectedInstallation(root, root + @"\AppRoute.Service.exe", @"C:\Users\user\owner-config.json") ||
                WindowsBrokerInspector.AppliesHere(PropagationFlags.InheritOnly) || !WindowsBrokerInspector.AppliesHere(PropagationFlags.None) ||
                WindowsBrokerInspector.DangerousRights(FileSystemRights.CreateDirectories, false) ||
                !WindowsBrokerInspector.DangerousRights(FileSystemRights.DeleteSubdirectoriesAndFiles, false) ||
                !WindowsBrokerInspector.DangerousRights(FileSystemRights.ChangePermissions, false) ||
                !WindowsBrokerInspector.DangerousRights(FileSystemRights.WriteData, true) ||
                !WindowsBrokerInspector.DangerousRights(FileSystemRights.AppendData, true) ||
                !WindowsBrokerInspector.IsInCodeTree(root, root + @"\sub\library.dll") ||
                WindowsBrokerInspector.IsInCodeTree(root, root + "-other")) return 1;
            string fixedRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinfluxExperimental");
            if (!WindowsBrokerInspector.IsPrivateRuntimeDirectory(fixedRoot, Path.Combine(fixedRoot, "runtime")) ||
                WindowsBrokerInspector.IsPrivateRuntimeDirectory(fixedRoot, Path.Combine(fixedRoot, "runtimes")) ||
                WindowsBrokerInspector.IsPrivateRuntimeDirectory(Path.Combine(fixedRoot, "other"), Path.Combine(fixedRoot, "other", "runtime"))) return 1;
            var state = new ExperimentalClient(new Fake("ok")).Send<ExperimentalState>(ExperimentalProtocol.GetState, new ExperimentalGetStatePayload()).GetAwaiter().GetResult();
            if (state.State != ExperimentalRunState.Idle) return 1;
            foreach (string mode in new[] { "wrongid", "duplicate", "badstate", "oldversion" }) { bool rejected = false; try { new ExperimentalClient(new Fake(mode)).Send<ExperimentalState>(ExperimentalProtocol.GetState, new ExperimentalGetStatePayload()).GetAwaiter().GetResult(); } catch (Exception) { rejected = true; } if (!rejected) return 1; }
            try { new UnavailableExperimentalTransport().Exchange([]); return 1; } catch (InvalidOperationException) { }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}



