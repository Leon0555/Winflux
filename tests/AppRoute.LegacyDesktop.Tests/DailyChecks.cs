using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using AppRoute.Contracts;

namespace AppRoute.Desktop;
internal static class DailyChecks
{
    internal sealed class Fake : IBrokerTransport
    {
        internal bool OldVersion, InvalidState, Offline, CommitSaves, LoseNextSaveReceipt; internal int Reads, Mutations; internal DailyRoutingState State = new() { State = ExperimentalRunState.Idle, SavedRevision = 0, ApplyPhase = DailyApplyPhase.None };
        internal Task? HoldNextSaveReceipt;
        internal Queue<DailyRoutingState> QueuedReads { get; } = new();
        internal DailyConfiguration? LastSaved; internal ExperimentalStopPayload? LastStop; internal ExperimentalStartPayload? LastStart;
        public Task<byte[]> Exchange(byte[] bytes)
        {
            if (Offline) throw new IOException("offline");
            var req = DailyRoutingProtocol.Parse<ExperimentalRequest>(bytes); if (DailyRoutingValidation.ValidateRequest(req).Count != 0) throw new Exception("invalid request");
            object payload;
            if (req.Operation == DailyRoutingProtocol.GetState)
            {
                Reads++;
                var current = QueuedReads.TryDequeue(out var queued) ? queued : State;
                payload = InvalidState ? current with { State = ExperimentalRunState.Running } : current;
            }
            else if (req.Operation == DailyRoutingProtocol.Save)
            {
                Mutations++;
                LastSaved = DailyRoutingProtocol.Parse<DailySavePayload>(Encoding.UTF8.GetBytes(req.Payload.GetRawText())).Configuration;
                var saved = new ExperimentalSaveResult(State.SavedRevision + 1);
                if (CommitSaves) State = State with { SavedRevision = saved.SavedRevision, SavedConfiguration = LastSaved };
                if (LoseNextSaveReceipt) { LoseNextSaveReceipt = false; throw new IOException("save receipt lost"); }
                payload = saved;
            }
            else if (req.Operation == DailyRoutingProtocol.Stop) { Mutations++; LastStop = DailyRoutingProtocol.Parse<ExperimentalStopPayload>(Encoding.UTF8.GetBytes(req.Payload.GetRawText())); payload = new ExperimentalAccepted(LastStop.RunId ?? Guid.NewGuid()); }
            else { Mutations++; LastStart = DailyRoutingProtocol.Parse<ExperimentalStartPayload>(Encoding.UTF8.GetBytes(req.Payload.GetRawText())); payload = new ExperimentalAccepted(Guid.NewGuid()); }
            var response = new ExperimentalResponse { Version = OldVersion ? new(2, 0) : new(DailyRoutingProtocol.Major, DailyRoutingProtocol.Minor), RequestId = req.RequestId, Success = true, Payload = JsonSerializer.SerializeToElement(payload, DailyRoutingProtocol.CreateJsonOptions()) };
            var data = JsonSerializer.SerializeToUtf8Bytes(response, DailyRoutingProtocol.CreateJsonOptions());
            if (req.Operation == DailyRoutingProtocol.Save && HoldNextSaveReceipt is { } held)
            {
                HoldNextSaveReceipt = null;
                return Release(held, data);
            }
            return Task.FromResult(data);
        }
        static async Task<byte[]> Release(Task held, byte[] data) { await held; return data; }
    }
    sealed class Delayed(Fake inner) : IBrokerTransport
    {
        internal bool Delay; TaskCompletionSource<byte[]>? pending; byte[]? response;
        public Task<byte[]> Exchange(byte[] bytes)
        {
            var request = DailyRoutingProtocol.Parse<ExperimentalRequest>(bytes); var result = inner.Exchange(bytes);
            if (Delay && request.Operation == DailyRoutingProtocol.GetState) { Delay = false; response = result.GetAwaiter().GetResult(); pending = new(); return pending.Task; }
            return result;
        }
        internal void Complete() => pending!.SetResult(response!);
    }
    internal sealed class UpstreamTestFake(Fake backend) : IBrokerTransport
    {
        internal bool Unsupported, Delay, Mismatch; internal int Requests; internal DailyTestOutcome Outcome = DailyTestOutcome.Succeeded; internal string? Reason;
        TaskCompletionSource<byte[]>? pending; byte[]? delayed;
        public Task<byte[]> Exchange(byte[] bytes)
        {
            var req = DailyRoutingProtocol.Parse<ExperimentalRequest>(bytes);
            if (req.Operation != DailyRoutingProtocol.TestUpstream) return backend.Exchange(bytes);
            if (DailyRoutingValidation.ValidateRequest(req).Count != 0) throw new Exception("invalid test request");
            Requests++; var input = DailyRoutingProtocol.Parse<DailyTestUpstreamPayload>(Encoding.UTF8.GetBytes(req.Payload.GetRawText()));
            var endpoint = backend.State.SavedConfiguration!.Upstreams.Single(p => p.Id == input.UpstreamId);
            var response = new ExperimentalResponse { Version = new(DailyRoutingProtocol.Major, DailyRoutingProtocol.Minor), RequestId = req.RequestId, Success = !Unsupported,
                Error = Unsupported ? new("invalid_request", "unsupported", false) : null,
                Payload = Unsupported ? null : JsonSerializer.SerializeToElement(new DailyTestUpstreamResult { UpstreamId = endpoint.Id, SavedRevision = input.ExpectedSavedRevision, Kind = endpoint.Kind, Ipv4 = Mismatch ? "192.0.2.99" : endpoint.Ipv4, Port = endpoint.Port, TestedAt = new DateTimeOffset(2026, 11, 27, 1, 2, 3, TimeSpan.Zero), Outcome = Outcome, ReasonCode = Reason }, DailyRoutingProtocol.CreateJsonOptions()) };
            var data = JsonSerializer.SerializeToUtf8Bytes(response, DailyRoutingProtocol.CreateJsonOptions());
            if (Delay) { Delay = false; delayed = data; pending = new(); return pending.Task; }
            return Task.FromResult(data);
        }
        internal void Complete() => pending!.SetResult(delayed!);
    }
    internal sealed class ApplyFake(Fake backend) : IBrokerTransport
    {
        internal string Mode = "reject"; internal int Requests; internal DailyApplyAccepted? Receipt;
        public Task<byte[]> Exchange(byte[] bytes)
        {
            var req = DailyRoutingProtocol.Parse<ExperimentalRequest>(bytes);
            if (req.Operation != DailyRoutingProtocol.Apply) return backend.Exchange(bytes);
            Requests++; var payload = DailyRoutingProtocol.Parse<DailyApplyPayload>(Encoding.UTF8.GetBytes(req.Payload.GetRawText()));
            if (Mode == "unknown") throw new IOException("lost");
            bool ok = Mode == "accept"; Receipt = ok ? new(Guid.NewGuid(), payload.RunId, payload.ExpectedSavedRevision + 1) : null;
            var response = new ExperimentalResponse { Version = new(3, 0), RequestId = req.RequestId, Success = ok, Error = ok ? null : new("online_apply_unvalidated", "unvalidated", false), Payload = ok ? JsonSerializer.SerializeToElement(Receipt, DailyRoutingProtocol.CreateJsonOptions()) : null };
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(response, DailyRoutingProtocol.CreateJsonOptions()));
        }
    }
    internal static void Run()
    {
        DailyConnectionsChecks.Run();
        static void Wait(Task value) => value.GetAwaiter().GetResult();
        static Task ClickStop(DailyPage page)
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(page.Dispatcher));
            try { return page.TestStop(); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }
        if (WindowsBrokerInspector.ParseMode("--daily-broker-service") != 3 || WindowsBrokerInspector.ParseMode("--experimental-broker-service") != 2 || WindowsBrokerInspector.ParseMode("--unknown") != 0 || WindowsBrokerInspector.ModeMatches(2, 3) || WindowsBrokerInspector.ModeMatches(3, 2) || !WindowsBrokerInspector.ModeMatches(3, 3) || !WindowsBrokerInspector.AcceptableStatus(1, 0, false) || WindowsBrokerInspector.AcceptableStatus(1, 0, true) || WindowsBrokerInspector.AcceptableStatus(4, 0, false)) throw new Exception("mode selection invalid");
        var upstreamA = Guid.NewGuid(); var upstreamB = Guid.NewGuid(); var ruleA = Guid.NewGuid(); var ruleB = Guid.NewGuid();
        var limitsPage = new DailyPage(new RoutingClient(new Fake()), () => BrokerAvailability.Running);
#if WINFLUX_ATTRIBUTED
        string[] expectedLimits = ["未匹配流量和 Direct 规则的所有协议直连", "回环流量豁免", "Proxy 和 Block 规则的非 TCP 流量阻止", "Proxy 和 Block 规则的 IPv6 流量阻止", "尚未实现私有网络绕过"];
#else
        string[] expectedLimits = ["未匹配流量 Direct", "回环流量豁免", "匹配的非 TCP 流量阻止", "Proxy 规则的 IPv6 流量阻止", "尚未实现私有网络绕过"];
#endif
        if (!limitsPage.TestLimitTexts.SequenceEqual(expectedLimits) || Enumerable.Range(0, 5).Any(i => !Equals(limitsPage.TestProxyLimit(i).Content, expectedLimits[i]) || System.Windows.Automation.AutomationProperties.GetAutomationId(limitsPage.TestProxyLimit(i)) != "WinfluxV3ProxyLimit" + (i + 1))) throw new Exception("daily scope confirmations changed unexpectedly");
        var config = new DailyConfiguration { SchemaVersion = DailyRoutingProtocol.SchemaVersion, Upstreams = [new() { Id = upstreamA, Name = "甲", Kind = ExperimentalProxyKind.Socks5, Ipv4 = "127.0.0.1", Port = 1080 }, new() { Id = upstreamB, Name = "乙", Kind = ExperimentalProxyKind.HttpConnect, Ipv4 = "192.0.2.8", Port = 8080 }], Rules = [new() { Id = ruleA, Executable = @"C:\QA\a.exe", Enabled = true, Action = ExperimentalAction.Proxy, UpstreamId = upstreamA }, new() { Id = ruleB, Executable = @"C:\QA\b.exe", Enabled = true, Action = ExperimentalAction.Proxy, UpstreamId = upstreamB }], Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true } };
        var firstBackend = new Fake(); var firstTransport = new UpstreamTestFake(firstBackend); var first = new DailyPage(new RoutingClient(firstTransport), () => BrokerAvailability.Running); first.ConfigureDaily(); Wait(first.Refresh());
        if (first.TestCanStart || first.GetTrayState().CanStart || !first.TestStartHint.Contains("添加代理")) throw new Exception("empty start guidance");
        first.SelectSection("代理服务器"); first.TestAddProxy(config.Upstreams[0]); first.TestConfirmProxyLimits(); first.SelectSection("应用规则"); first.SelectSection("代理服务器"); var firstDraft = first.TestDraft();
        if (firstDraft.Rules.Count != 0 || firstDraft.Upstreams.Single() != config.Upstreams[0]) throw new Exception("first proxy draft or confirmation lost");
        Wait(first.TestSave()); if (firstBackend.LastSaved?.Rules.Count != 0 || first.TestDirty || first.TestCanStart || first.GetTrayState().CanStart || !first.TestStartHint.Contains("至少一条规则")) throw new Exception("first proxy save or start guidance");
        firstBackend.State = firstBackend.State with { SavedRevision = 1, SavedConfiguration = firstBackend.LastSaved }; Wait(first.TestProxy(upstreamA)); if (!first.TestProxyText(upstreamA).Contains("测试通过")) throw new Exception("first proxy test");
        first.TestNavigateFlow("代理服务器"); if (first.TestSelectedSection != "代理服务器") throw new Exception("flow proxy navigation"); first.TestNavigateFlow("应用规则"); if (first.TestSelectedSection != "应用规则") throw new Exception("flow rule navigation");
        int firstMutations = firstBackend.Mutations; Wait(first.TestStart()); if (firstBackend.Mutations != firstMutations) throw new Exception("empty rule start sent");
        var disabled = config with { Rules = config.Rules.Select(r => r with { Enabled = false }).ToArray() }; var disabledBackend = new Fake { State = new() { State = ExperimentalRunState.Stopped, SavedRevision = 1, SavedConfiguration = disabled, ApplyPhase = DailyApplyPhase.None } }; var disabledPage = new DailyPage(new RoutingClient(disabledBackend), () => BrokerAvailability.Running); Wait(disabledPage.Refresh()); if (disabledPage.TestCanStart || disabledPage.GetTrayState().CanStart || !disabledPage.TestStartHint.Contains("启用")) throw new Exception("disabled rules start");
        var fake = new Fake { State = new() { State = ExperimentalRunState.Stopped, SavedRevision = 1, SavedConfiguration = config, ApplyPhase = DailyApplyPhase.None } };
        var failureBackend = new Fake { State = fake.State with { ReasonCode = "daily_driver_open_failed_1450" }, CommitSaves = true };
        var failurePage = new DailyPage(new RoutingClient(new UpstreamTestFake(failureBackend)), () => BrokerAvailability.Running); Wait(failurePage.Refresh());
        if (!failurePage.TestStartHintVisible || !failurePage.TestStartHint.Contains("未开始分流") || !failurePage.TestStartHint.Contains("可能直接联网") || failurePage.TestStartHint.Contains("1450") || failurePage.TestStartText != "重试启动" || !failurePage.TestCanStart || failureBackend.Mutations != 0) throw new Exception("driver resource failure guidance");
        if (!failurePage.TestHasFailureDetails || failurePage.TestFailureDetails != "") throw new Exception("driver details not initially collapsed");
        failurePage.TestToggleFailureDetails(); Wait(failurePage.Refresh());
        if (!failurePage.TestFailureDetails.Contains("错误码 1450") || !failurePage.TestFailureDetails.Contains("WinDivert64.sys") || !failurePage.TestFailureDetails.Contains("拦截记录") || failureBackend.Mutations != 0) throw new Exception("driver details lost on refresh");
        failurePage.TestToggleFailureDetails();
        if (failurePage.TestFailureDetails != "") throw new Exception("driver details did not collapse");
        failurePage.SelectSection("代理服务器"); failurePage.TestRename(upstreamA, "故障后编辑");
        if (!failurePage.TestDirty || failurePage.TestCanStart || failurePage.GetTrayState().CanStart || !failurePage.TestStartHint.Contains("自动保存") || !failurePage.TestStartHint.Contains("未开始分流")) throw new Exception("failure dirty guidance");
        Wait(failurePage.TestStart()); if (failureBackend.Mutations != 0) throw new Exception("dirty retry sent");
        Wait(failurePage.TestSave()); if (failurePage.TestDirty || failureBackend.LastSaved?.Upstreams[0].Name != "故障后编辑" || !failurePage.TestCanStart) throw new Exception("failure draft save");
        Wait(failurePage.TestProxy(upstreamA)); if (failurePage.TestProxyText(upstreamA) != "测试通过") throw new Exception("failure proxy test");
        if (!failurePage.TestProxyDetail(upstreamA).Contains("仅验证代理")) throw new Exception("proxy probe implies successful routing");
        if (!failurePage.TestHasFailureDetails || failurePage.TestStartText != "重试启动") throw new Exception("save or proxy test cleared the failed start");
        Wait(failurePage.Refresh());
        if (!failurePage.TestHasFailureDetails || failurePage.TestStartText != "重试启动") throw new Exception("refresh cleared the failed start");
        int beforeRetry = failureBackend.Mutations; Wait(failurePage.TestStart()); if (failureBackend.Mutations != beforeRetry + 1 || failureBackend.LastStart?.DurationSeconds is not null || failureBackend.LastStart?.ExpectedSavedRevision != failureBackend.State.SavedRevision) throw new Exception("manual retry request");
        failureBackend.State = failureBackend.State with { ReasonCode = "daily_driver_open_failed_5" }; Wait(failurePage.Refresh());
        failurePage.TestToggleFailureDetails();
        if (!failurePage.TestStartHintVisible || !failurePage.TestFailureDetails.Contains("错误码 5") || !failurePage.TestStartHint.Contains("未开始分流") || failurePage.TestStartText != "重试启动") throw new Exception("driver open failure guidance");
        failureBackend.State = failureBackend.State with { ReasonCode = "daily_driver_open_failed_1450SECRET" }; Wait(failurePage.Refresh());
        if (failurePage.TestHasFailureDetails || failurePage.TestFailureDetails != "") throw new Exception("driver details not cleared");
        if (failurePage.TestStartHint.Contains("SECRET") || failurePage.TestStatus.Contains("SECRET") || failurePage.TestStartHint.Contains("未开始分流")) throw new Exception("untrusted driver reason displayed");
        failureBackend.State = failureBackend.State with { State = ExperimentalRunState.Unknown, ReasonCode = "daily_stop_unverified" }; Wait(failurePage.Refresh());
        if (!failurePage.TestStartHintVisible || !failurePage.TestStartHint.Contains("停止未确认") || !failurePage.TestStartHint.Contains("重新核查") || failurePage.TestCanStart || failurePage.TestStartText != "启动" || failurePage.TestStartHint.Contains("未开始分流")) throw new Exception("unverified stop guidance");
        var testBackend = new Fake { State = fake.State }; var testTransport = new UpstreamTestFake(testBackend); var testPage = new DailyPage(new RoutingClient(testTransport), () => BrokerAvailability.Running); testPage.ConfigureDaily(); Wait(testPage.Refresh());
        if (!testPage.TestProxyEnabled(upstreamA)) throw new Exception("saved proxy test disabled");
        Wait(testPage.TestProxy(upstreamA)); if (testPage.TestProxyText(upstreamA) != "测试通过" || !testPage.TestProxyDetail(upstreamA).Contains("连接页") || testPage.TestProxyText(upstreamB) != "尚未测试") throw new Exception("proxy test results not independent");
        testTransport.Unsupported = true; Wait(testPage.TestProxy(upstreamB)); if (testPage.TestProxyText(upstreamB) != "测试不可用" || !testPage.TestProxyDetail(upstreamB).Contains("不支持")) throw new Exception("old service result missing"); testTransport.Unsupported = false;
        testPage.TestProxyAddress(upstreamA, "192.0.2.9"); if (testPage.TestProxyText(upstreamA).Contains("测试通过") || testPage.TestProxyEnabled(upstreamA)) throw new Exception("address change did not invalidate");
        testPage.TestProxyAddress(upstreamA, "127.0.0.1"); if (testPage.TestProxyText(upstreamA).Contains("测试通过") || !testPage.TestProxyEnabled(upstreamA)) throw new Exception("old result revived");
        testTransport.Delay = true; Task oldTest = testPage.TestProxy(upstreamA); testPage.TestProxyKind(upstreamA, ExperimentalProxyKind.HttpConnect); testPage.TestProxyKind(upstreamA, ExperimentalProxyKind.Socks5); testTransport.Complete(); Wait(oldTest);
        if (testPage.TestProxyText(upstreamA).Contains("测试通过")) throw new Exception("late result revived after edit");
        testTransport.Mismatch = true; Wait(testPage.TestProxy(upstreamA)); if (testPage.TestProxyText(upstreamA) != "测试未确认" || !testPage.TestProxyDetail(upstreamA).Contains("不一致")) throw new Exception("mismatched endpoint accepted"); testTransport.Mismatch = false;
        testTransport.Outcome = DailyTestOutcome.Failed; testTransport.Reason = "probe_connect_failed"; Wait(testPage.TestProxy(upstreamA)); if (testPage.TestProxyText(upstreamA) != "测试失败" || !testPage.TestProxyDetail(upstreamA).Contains("无法连接代理")) throw new Exception("failure reason not visible below the row");
        testTransport.Outcome = DailyTestOutcome.Succeeded; testTransport.Reason = null; Wait(testPage.TestProxy(upstreamA)); testPage.TestProxyPort(upstreamA, "1081"); testPage.TestProxyPort(upstreamA, "1080"); if (testPage.TestProxyText(upstreamA).Contains("测试通过") || testPage.TestProxyDetail(upstreamA).Length != 0) throw new Exception("port change did not invalidate");
        Wait(testPage.TestProxy(upstreamA)); testBackend.State = testBackend.State with { SavedRevision = 2 }; Wait(testPage.TestAutoRefresh()); if (testPage.TestProxyText(upstreamA).Contains("测试通过")) throw new Exception("new saved revision kept old result");

        foreach (var defect in new[] { "old", "invalid" }) { fake.OldVersion = defect == "old"; fake.InvalidState = defect == "invalid"; bool rejected = false; try { Wait(new RoutingClient(fake).Send<DailyRoutingState>(DailyRoutingProtocol.GetState, new DailyGetStatePayload())); } catch { rejected = true; } if (!rejected) throw new Exception("invalid v3 response accepted"); }
        fake.OldVersion = fake.InvalidState = false; var page = new DailyPage(new RoutingClient(fake), () => BrokerAvailability.Running); page.ConfigureDaily(); Wait(page.Refresh());
        var control = page.TestFirstRuleControl; if (!page.TestFirstRuleCollapsed) throw new Exception("saved rule editor not collapsed"); Wait(page.TestAutoRefresh()); if (control is null || !ReferenceEquals(control, page.TestFirstRuleControl)) throw new Exception("unchanged revision rebuilt fields");
        var loaded = page.TestDraft(); if (loaded.Upstreams.Count != 2 || loaded.Rules[0].UpstreamId != upstreamA || loaded.Rules[1].UpstreamId != upstreamB || !page.TestIsReferenced(upstreamA)) throw new Exception("proxy references lost");
        if (!page.GetTrayState().CanStart || page.GetTrayState().CanStop) throw new Exception("stopped tray state invalid");
        page.SelectSection("代理服务器"); page.TestRename(upstreamA, "甲改名"); if (page.GetTrayState().CanStart || page.TestCanStart || !page.TestStartHint.Contains("自动保存")) throw new Exception("dirty start allowed"); int beforeDirtyStart = fake.Mutations; Wait(page.TestStart()); if (fake.Mutations != beforeDirtyStart) throw new Exception("dirty start sent"); page.SelectSection("应用规则"); Wait(page.TestAutoRefresh());
        var edit = page.TestDraft(); if (!page.TestDirty || edit.Upstreams[0].Name != "甲改名" || edit.Rules[0].UpstreamId != upstreamA || edit.Rules[1].UpstreamId != upstreamB) throw new Exception("cross-page draft lost");
        page.TestSetAction(ruleA, ExperimentalAction.Direct); if (page.TestDraft().Rules[0].UpstreamId is not null || page.TestIsReferenced(upstreamA)) throw new Exception("direct retained proxy reference");
        page.TestSetAction(ruleA, ExperimentalAction.Proxy); if (!page.TestRuleHint(ruleA).Contains("还需选择上游代理")) throw new Exception("missing proxy guidance absent");
        page.TestSelectUpstream(ruleA, upstreamA); if (!page.TestRuleHint(ruleA).Contains("自动保存") || !page.TestIsReferenced(upstreamA)) throw new Exception("selected proxy guidance invalid");
        page.TestLoadDraft(edit); Wait(page.TestSave()); if (fake.LastSaved?.Rules[1].UpstreamId != upstreamB || page.TestDirty) throw new Exception("save lost references");
        Wait(page.TestStart());
        if (fake.LastStart is not { ExpectedSavedRevision: 2, DurationSeconds: null }) throw new Exception("continuous start invalid");
        Wait(page.Refresh()); fake.LastStart = null;
        Wait(page.TrayStart());
        if (fake.LastStart is not { ExpectedSavedRevision: 1, DurationSeconds: null }) throw new Exception("continuous tray start invalid");
        var run = Guid.NewGuid(); fake.State = new() { State = ExperimentalRunState.Running, SavedRevision = 1, SavedConfiguration = config, RunId = run, ActiveSavedRevision = 1, NativeRevision = 1, ActivePublicationId = Guid.NewGuid(), ActiveConfiguration = config, ApplyPhase = DailyApplyPhase.None };
        var directConfig = config with { Upstreams = [], Rules = [config.Rules[0] with { Action = ExperimentalAction.Direct, UpstreamId = null }, config.Rules[1] with { Action = ExperimentalAction.Block, UpstreamId = null }] }; var directFake = new Fake { State = new() { State = ExperimentalRunState.Stopped, SavedRevision = 1, SavedConfiguration = directConfig, ApplyPhase = DailyApplyPhase.None } }; var directPage = new DailyPage(new RoutingClient(directFake), () => BrokerAvailability.Running); Wait(directPage.Refresh()); if (!directPage.TestCanStart || !directPage.GetTrayState().CanStart || !directPage.TestFlowHint.Contains("按需")) throw new Exception("direct block wrongly require proxy test"); Wait(directPage.TestStart()); if (directFake.LastStart is null) throw new Exception("direct block start not sent");
        var flowFake = new Fake { State = fake.State }; var flowPage = new DailyPage(new RoutingClient(flowFake), () => BrokerAvailability.Running); Wait(flowPage.Refresh()); if (!flowPage.TestCanViewConnections || !flowPage.TestFlowHint.Contains("运行已读回")) throw new Exception("running flow not available"); flowPage.TestNavigateFlow("连接"); if (flowPage.TestSelectedSection != "连接") throw new Exception("flow connection navigation"); flowFake.Offline = true; Wait(flowPage.TestAutoRefresh()); if (flowPage.TestCanViewConnections || !flowPage.TestFlowHint.Contains("服务可用")) throw new Exception("offline flow claimed running");
        var hintBackend = new Fake { State = new() { State = ExperimentalRunState.Stopped, SavedRevision = 1, SavedConfiguration = config, ApplyPhase = DailyApplyPhase.None } }; var hintPage = new DailyPage(new RoutingClient(hintBackend), () => BrokerAvailability.Running); Wait(hintPage.Refresh()); var hintControl = hintPage.TestFirstRuleControl; hintPage.SelectSection("运行状态"); hintBackend.State = fake.State; Wait(hintPage.TestAutoRefresh()); hintPage.SelectSection("应用规则"); if (!hintPage.TestRuleHint(ruleA).Contains("应用更改")) throw new Exception("running readback kept save hint"); hintPage.TestPickRuleFile(ruleA, @"C:\QA\a.exe"); hintPage.TestRename(upstreamA, "草稿"); hintBackend.State = hintBackend.State with { State = ExperimentalRunState.Stopped, RunId = run, ActiveSavedRevision = null, NativeRevision = null, ActivePublicationId = null, ActiveConfiguration = null }; Wait(hintPage.TestAutoRefresh()); if (!hintPage.TestRuleHint(ruleA).Contains("自动保存") || !hintPage.TestRuleHint(ruleA).Contains("已选择文件") || !hintPage.TestDirty || hintPage.TestDraft().Upstreams[0].Name != "草稿" || !ReferenceEquals(hintControl, hintPage.TestFirstRuleControl)) throw new Exception("stopped hint or draft lost");
        var dirtyStopBackend = new Fake { State = fake.State }; var dirtyStopPage = new DailyPage(new RoutingClient(dirtyStopBackend), () => BrokerAvailability.Running); Wait(dirtyStopPage.Refresh()); dirtyStopPage.TestRename(upstreamA, "待保存"); if (!dirtyStopPage.TestCanStop || !dirtyStopPage.GetTrayState().CanStop) throw new Exception("dirty stop disabled"); dirtyStopBackend.QueuedReads.Enqueue(new DailyRoutingState { State = ExperimentalRunState.Stopped, RunId = run, SavedRevision = 1, SavedConfiguration = config, ApplyPhase = DailyApplyPhase.None }); Wait(dirtyStopPage.TrayStop()); if (dirtyStopBackend.LastStop?.RunId != run || !dirtyStopPage.TestDirty || dirtyStopPage.TestDraft().Upstreams[0].Name != "待保存") throw new Exception("dirty stop failed");
        var applyBackend = new Fake { State = fake.State }; var applyTransport = new ApplyFake(applyBackend); var applyPage = new DailyPage(new RoutingClient(applyTransport), () => BrokerAvailability.Running); applyPage.ConfigureDaily(); Wait(applyPage.Refresh()); applyPage.TestRename(upstreamA, "待应用");
        applyPage.TestRename(upstreamA, ""); Wait(applyPage.TestApply()); if (!applyPage.TestFormError.Contains("请检查配置") || applyTransport.Requests != 0) throw new Exception("apply field validation"); applyPage.TestRename(upstreamA, "待应用");
        applyPage.TestSetAction(ruleA, ExperimentalAction.Direct); applyPage.TestSetAction(ruleA, ExperimentalAction.Proxy); applyPage.SelectSection("代理服务器"); applyPage.TestProxyPort(upstreamA, "坏端口"); Wait(applyPage.TestApply()); if (!applyPage.TestFormError.Contains("端口") || applyPage.TestSelectedSection != "代理服务器") throw new Exception("earlier port error redirected to upstream"); applyPage.TestProxyPort(upstreamA, "0"); Wait(applyPage.TestApply()); if (!applyPage.TestFormError.Contains("端口") || applyPage.TestSelectedSection != "代理服务器") throw new Exception("out of range port redirected"); applyPage.TestProxyPort(upstreamA, "1080"); applyPage.TestRulePath(ruleA, "not-exe"); Wait(applyPage.TestApply()); if (!applyPage.TestFormError.Contains(".exe") || applyPage.TestSelectedSection != "代理服务器") throw new Exception("earlier path error redirected"); applyPage.TestRulePath(ruleA, @"C:\QA\a.exe"); Wait(applyPage.TestApply()); if (!applyPage.TestFormError.Contains("请选择上游代理")) throw new Exception("missing upstream error"); Wait(applyPage.TestAutoRefresh()); if (!applyPage.TestFormError.Contains("请选择上游代理") || !applyPage.TestStatus.Contains("规则修订 1 已生效")) throw new Exception("refresh lost apply error or active status"); applyPage.TestSelectUpstream(ruleA, upstreamA); applyPage.TestFinishEditor(); if (applyPage.TestFormError.Length != 0 || !applyPage.TestRuleHint(ruleA).Contains("应用更改") || !applyPage.TestCanStop || !applyPage.GetTrayState().CanStop) throw new Exception("fixed upstream guidance or dirty stop");
        Wait(applyPage.TestApply()); if (!applyPage.TestStatus.Contains("尚未验证") || !applyPage.TestDirty || !applyPage.TestCommitNotice.Contains("应用被拒绝")) throw new Exception($"apply rejection: {applyPage.TestStatus}; banner={applyPage.TestCommitNotice}; draft={applyPage.TestDirty}");
        applyPage.SelectSection("应用规则"); Wait(applyPage.Refresh()); if (!applyPage.TestCanApply || applyPage.TestDraft().Upstreams[0].Name != "待应用" || !applyPage.TestStatus.Contains("规则修订 1 已生效") || !applyPage.TestStatus.Contains("有未保存编辑") || !applyPage.TestCommitNotice.Contains("应用被拒绝") || !applyPage.TestCommitNotice.Contains("修订 1")) throw new Exception("rejected draft recovery");
        applyTransport.Mode = "accept"; Wait(applyPage.TestApply()); if (!applyPage.TestStatus.Contains("等待") || !applyPage.TestDirty || applyPage.TestCanApply || !applyPage.TestCommitNotice.Contains("等待生效确认")) throw new Exception("apply acceptance claimed confirmed");
        applyBackend.Offline = true; Wait(applyPage.TestAutoRefresh()); int requestsAfterAcceptance = applyTransport.Requests;
        Wait(applyPage.TestCheckCommit());
        if (applyTransport.Requests != requestsAfterAcceptance || !applyPage.TestCommitNotice.Contains("服务已受理，暂时无法确认") || !applyPage.TestDirty)
            throw new Exception("offline accepted apply lost receipt context or resent the request");
        applyBackend.Offline = false;
        var receipt = applyTransport.Receipt!; applyBackend.State = fake.State with { State = ExperimentalRunState.Unknown, SavedRevision = 2, SavedConfiguration = applyPage.TestDraft(), ActiveSavedRevision = null, ActiveConfiguration = null, ActivePublicationId = null, NativeRevision = null, ApplyPhase = DailyApplyPhase.Applying, ApplyOperationId = receipt.OperationId }; Wait(applyPage.TestAutoRefresh());
        if (!applyPage.TestStatus.Contains("等待确认") || !applyPage.TestDirty) throw new Exception("apply pending");
        var applyingState = applyBackend.State; applyBackend.State = fake.State with { SavedRevision = 2, SavedConfiguration = applyPage.TestDraft(), ActiveSavedRevision = 2, ActiveConfiguration = applyPage.TestDraft(), ApplyPhase = DailyApplyPhase.Confirmed, ApplyOperationId = Guid.NewGuid() }; Wait(applyPage.TestAutoRefresh()); if (!applyPage.TestDirty || applyPage.TestStatus.Contains("已生效")) throw new Exception("unrelated apply confirmed"); applyBackend.State = applyingState;
        applyBackend.State = fake.State with { SavedRevision = 2, SavedConfiguration = applyPage.TestDraft(), ActiveSavedRevision = 2, ActiveConfiguration = applyPage.TestDraft(), ApplyPhase = DailyApplyPhase.Confirmed, ApplyOperationId = receipt.OperationId }; Wait(applyPage.TestAutoRefresh());
        if (!applyPage.TestStatus.Contains("应用已确认") || applyPage.TestDirty || !applyPage.TestCommitVisible || !applyPage.TestCommitNotice.Contains("更改已生效") || !applyPage.TestCommitNotice.Contains("修订 2")) throw new Exception("apply confirmation"); int afterConfirmRequests = applyTransport.Requests; applyPage.SelectSection("代理服务器"); Wait(applyPage.TestAutoRefresh()); applyPage.SelectSection("应用规则"); if (!applyPage.TestCommitVisible || !applyPage.TestCommitNotice.Contains("更改已生效") || applyTransport.Requests != afterConfirmRequests) throw new Exception("confirmed notice lost on readback");
        var laterBackend = new Fake { State = fake.State }; var laterTransport = new ApplyFake(laterBackend) { Mode = "accept" }; var laterPage = new DailyPage(new RoutingClient(laterTransport), () => BrokerAvailability.Running); Wait(laterPage.Refresh()); laterPage.TestRename(upstreamA, "已提交"); var submitted = laterPage.TestDraft(); Wait(laterPage.TestApply()); laterPage.TestRename(upstreamA, "后续草稿"); var laterReceipt = laterTransport.Receipt!; laterBackend.State = fake.State with { SavedRevision = 2, SavedConfiguration = submitted, ActiveSavedRevision = 2, ActiveConfiguration = submitted, ApplyPhase = DailyApplyPhase.Confirmed, ApplyOperationId = laterReceipt.OperationId }; Wait(laterPage.TestAutoRefresh()); if (!laterPage.TestDirty || !laterPage.TestCommitNotice.Contains("另有更改待应用") || laterPage.TestDraft().Upstreams[0].Name != "后续草稿") throw new Exception("confirmed older apply lost later edit");
        applyPage.TestRename(upstreamA, ""); Wait(applyPage.TestApply()); if (!applyPage.TestFormError.Contains("请检查配置") || !applyPage.TestStatus.Contains("上次应用已确认") || !applyPage.TestStatus.Contains("规则修订 2 已生效") || !applyPage.TestStatus.Contains("有未保存编辑")) throw new Exception("previous apply confirmation mislabeled"); applyPage.TestRename(upstreamA, "新草稿"); Wait(applyPage.TestApply()); var rejectedReceipt = applyTransport.Receipt!; applyPage.TestRename(upstreamA, "后续编辑");
        applyBackend.State = applyBackend.State with { SavedRevision = 3, SavedConfiguration = config, ApplyPhase = DailyApplyPhase.Rejected, ApplyOperationId = rejectedReceipt.OperationId }; Wait(applyPage.TestAutoRefresh());
        if (!applyPage.TestStatus.Contains("应用被拒绝") || !applyPage.TestStatus.Contains("规则修订 2 已生效") || !applyPage.TestStatus.Contains("有未保存编辑") || !applyPage.TestDirty || applyPage.TestDraft().Upstreams[0].Name != "后续编辑" || !applyPage.TestCanApply) throw new Exception("apply rejection lost later edits");
        applyPage.TestRename(upstreamA, "未知草稿"); applyTransport.Mode = "unknown"; Wait(applyPage.TestApply()); if (!applyPage.TestStatus.Contains("结果未知") || !applyPage.TestDirty || applyPage.TestCanApply) throw new Exception("apply unknown");
        if (applyPage.TestCanStop || applyPage.GetTrayState().CanStop) throw new Exception("stop allowed without fresh read");
        var unknownRunState = applyBackend.State; applyBackend.State = unknownRunState with { RunId = Guid.NewGuid() }; Wait(applyPage.TestAutoRefresh()); if (applyPage.TestCanStop || applyPage.GetTrayState().CanStop) throw new Exception("unrelated run can stop"); applyBackend.State = unknownRunState;
        Wait(applyPage.TestAutoRefresh()); if (applyPage.TestStatus.Contains("已生效") || applyPage.TestCanApply || !applyPage.TestDirty) throw new Exception("unknown apply claimed active");
        int beforeCheckRequests = applyTransport.Requests; Wait(applyPage.TestCheckCommit()); if (applyTransport.Requests != beforeCheckRequests || !applyPage.TestCommitNotice.Contains("应用结果待确认")) throw new Exception("unknown recheck resent or claimed result");
        if (!applyPage.TestCanStop || !applyPage.GetTrayState().CanStop || applyPage.GetTrayState().CanStart) throw new Exception("fresh run did not allow stop");
        var recoveryStopped = new DailyRoutingState { State = ExperimentalRunState.Stopped, RunId = run, SavedRevision = 3, SavedConfiguration = config, ApplyPhase = DailyApplyPhase.None };
        applyBackend.QueuedReads.Enqueue(recoveryStopped); Wait(applyPage.TrayStop()); if (applyBackend.LastStop?.RunId != run || !applyPage.TestCanSave || !applyPage.TestDirty || applyPage.TestDraft().Upstreams[0].Name != "未知草稿") throw new Exception("tray recovery stop or draft");
        Wait(applyPage.TestSave()); if (applyPage.TestDirty || applyBackend.LastSaved?.Upstreams[0].Name != "未知草稿") throw new Exception("stopped draft save");
        Wait(page.Refresh()); if (page.TestCanSave || !page.GetTrayState().CanStop || page.GetTrayState().CanStart || !page.TestStatus.Contains("规则修订 1 已生效")) throw new Exception("running save or readback invalid");
        var stopUnknown = new DailyRoutingState
        {
            State = ExperimentalRunState.Unknown, SavedRevision = 1, SavedConfiguration = config, RunId = run,
            ApplyPhase = DailyApplyPhase.None, ReasonCode = "daily_worker_exit_unconfirmed"
        };
        var stopped = stopUnknown with { State = ExperimentalRunState.Stopped, ReasonCode = "daily_stopped" };
        fake.QueuedReads.Enqueue(stopUnknown);
        fake.QueuedReads.Enqueue(stopped);
        int readsBeforeStop = fake.Reads;
        int mutationsBeforeStop = fake.Mutations;
        Task stop = ClickStop(page);
        if (stop.IsCompleted || fake.Reads != readsBeforeStop + 1 || !page.TestStatus.Contains("即将自动复查"))
            throw new Exception("stop did not wait for delayed readback");
        TrayChecks.WaitForDispatcher(stop);
        if (fake.Reads != readsBeforeStop + 2 || fake.Mutations != mutationsBeforeStop + 1 ||
            fake.LastStop?.RunId != run || !page.TestStatus.StartsWith("已停止") || !page.TestCanStart)
            throw new Exception("delayed readback did not confirm the original run");

        fake.State = stopUnknown;
        Wait(page.Refresh());
        if (page.TestCanSave || page.TestCanStart || !page.TestCanStop || page.TestStatus.Contains("已生效"))
            throw new Exception("unknown state invalid");
        readsBeforeStop = fake.Reads;
        mutationsBeforeStop = fake.Mutations;
        TrayChecks.WaitForDispatcher(ClickStop(page));
        if (fake.Reads != readsBeforeStop + 2 || fake.Mutations != mutationsBeforeStop + 1 ||
            !page.TestStatus.StartsWith("状态未知") || page.TestStatus.Contains("即将自动复查") || page.TestCanStart)
            throw new Exception("persistent Unknown did not stay unconfirmed");

        fake.QueuedReads.Enqueue(stopUnknown);
        fake.QueuedReads.Enqueue(stopped with { RunId = Guid.NewGuid() });
        TrayChecks.WaitForDispatcher(ClickStop(page));
        if (!page.TestStatus.StartsWith("状态未知") || page.TestCanStart)
            throw new Exception("another run's Stopped state confirmed the previous stop");
        fake.State = new() { State = ExperimentalRunState.Unknown, SavedRevision = 1, SavedConfiguration = config, ApplyPhase = DailyApplyPhase.None };
        Wait(page.Refresh()); int before = fake.Mutations; if (page.GetTrayState().CanStop || page.GetTrayState().CanStart || page.TestCanStop || page.TestCanStart) throw new Exception("unknown without run must not stop or start"); Wait(page.TestStop()); if (fake.Mutations != before) throw new Exception("null v3 stop sent");
        fake.State = fake.State with { ActiveConfiguration = config, ActiveSavedRevision = 1, NativeRevision = 1, ActivePublicationId = Guid.NewGuid(), RunId = Guid.NewGuid() }; bool badUnknownRejected = false;
        try { Wait(new RoutingClient(fake).Send<DailyRoutingState>(DailyRoutingProtocol.GetState, new DailyGetStatePayload())); } catch { badUnknownRejected = true; } if (!badUnknownRejected) throw new Exception("unknown active state accepted");
        fake.Offline = true; Wait(page.Refresh()); if (page.TestCanSave || page.TestCanStart || page.TestCanStop || !page.TestStatus.Contains("未切换到旧服务")) throw new Exception("v3 offline fallback");
        var raceFake = new Fake { State = new() { State = ExperimentalRunState.Stopped, SavedRevision = 1, SavedConfiguration = config, ApplyPhase = DailyApplyPhase.None } };
        var delayed = new Delayed(raceFake); var race = new DailyPage(new RoutingClient(delayed), () => BrokerAvailability.Running); race.ConfigureDaily(); Wait(race.Refresh()); delayed.Delay = true; Task oldRead = race.TestAutoRefresh(); Wait(race.TestStart()); delayed.Complete(); Wait(oldRead);
        if (!race.TestStatus.Contains("启动请求已接受") || race.TestCanStart || raceFake.Mutations != 1) throw new Exception("stale v3 read replaced accepted start");

    }
}

