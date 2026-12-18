using System.Buffers.Binary;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class WorkerStartupDiagnosticChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string name) { if (!condition) throw new Exception("FAILED: " + name); passed++; Console.WriteLine("PASS " + name); }
        void Reject(Action action, string name) { bool denied = false; try { action(); } catch (Exception e) when (e is InvalidDataException or JsonException) { denied = true; } Check(denied, name); }
        const string owner = "S-1-5-21-101-202-303-1001";
        var config = new ExperimentalConfiguration
        {
            SchemaVersion = 2, Proxy = new() { Kind = ExperimentalProxyKind.HttpConnect, Ipv4 = "127.0.0.1", Port = 7890 },
            Rules = [new() { Executable = @"C:\WINDOWS\System32\curl.exe", Action = ExperimentalAction.Block }, new() { Executable = @"C:\WINDOWS\System32\WindowsPowerShell\v1.0\powershell.exe", Action = ExperimentalAction.Direct }],
            Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true }
        };
        var app = DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe" + '\0'));
        var phases = new[] { WorkerStartupPhase.ApplicationIdentity, WorkerStartupPhase.DeviceOpen, WorkerStartupPhase.InitialQuery, WorkerStartupPhase.Stage, WorkerStartupPhase.Activate, WorkerStartupPhase.ActivationReadback };
        foreach (var phase in phases)
        {
            var diagnostic = new WorkerStartupDiagnostic(); var original = new Win32Exception(5, @"SECRET C:\sensitive.exe 192.0.2.3 password");
            Exception? caught = null;
            try { diagnostic.Run<int>(phase, () => throw original); } catch (Exception e) { caught = e; }
            Check(ReferenceEquals(original, caught), "diagnostic preserves original thrown exception at " + phase);
            diagnostic.Capture(new IOException("later cleanup failure"));
            Check(diagnostic.Failure is { Error: "Win32", Win32Error: 5 } value && value.Phase == phase.ToString(), "first failure and phase survive later cleanup at " + phase);
            string json = JsonSerializer.Serialize(diagnostic.Failure, ExperimentalBrokerStore.Json);
            Check(Encoding.UTF8.GetByteCount(json) <= 512 && !json.Contains("SECRET") && !json.Contains("sensitive") && !json.Contains("192.0.2.3") && !json.Contains("password"), "diagnostic bounded/redacted at " + phase);
        }
        var successful = new WorkerStartupDiagnostic();
        var plan = successful.Run(WorkerStartupPhase.ApplicationIdentity, () => ManagedExperimentalWorker.ToPlan(config, owner, _ => app));
        Check(successful.Failure is null && plan.Rules.Select(r => r.Action).SequenceEqual(new[] { DriverRuleAction.Block, DriverRuleAction.Direct }), "exact Block+explicit Direct plan remains unchanged through successful diagnostic wrapper");
        int resolves = 0; var failedResolution = new WorkerStartupDiagnostic();
        try { failedResolution.Run(WorkerStartupPhase.ApplicationIdentity, () => ManagedExperimentalWorker.ToPlan(config, owner, _ => ++resolves == 2 ? throw new UnauthorizedAccessException("private path") : app)); } catch (UnauthorizedAccessException) { }
        Check(resolves == 2 && failedResolution.Failure is { Phase: "ApplicationIdentity", Error: "Access" }, "failure resolving second exact rule is separated from native stages");
        var policy = new ExperimentalDriverPolicy(plan.OwnerSid, plan.Rules);
        foreach (var failedCommand in new[] { DriverCommand.Stage, DriverCommand.Activate })
        {
            using var transport = new Transport(failedCommand); using var control = new ExperimentalDriverControlSession(transport);
            var diagnostic = new WorkerStartupDiagnostic(); control.Query();
            var phase = failedCommand == DriverCommand.Stage ? WorkerStartupPhase.Stage : WorkerStartupPhase.Activate;
            if (failedCommand == DriverCommand.Activate) control.Stage(policy, 0, 1);
            DriverOperationException? original = null;
            try { diagnostic.Run(phase, () => failedCommand == DriverCommand.Stage ? control.Stage(policy, 0, 1) : control.Activate(0, 1)); } catch (DriverOperationException e) { original = e; }
            Check(original is not null && diagnostic.Failure is { Error: "DriverOperation", OperationStatus: 0xC000000D } value && value.Phase == phase.ToString(), "real control-session fake operation failure retains phase and exact NTSTATUS for " + failedCommand);
            Check(control.UncertainMutation is null && transport.Commands.Count(c => c == failedCommand) == 1, "diagnostic does not retry or change definite operation outcome for " + failedCommand);
        }
        var unknown = new WorkerStartupDiagnostic(); unknown.Run(WorkerStartupPhase.DeviceOpen, () => true);
        unknown.Capture(new DriverOutcomeUnknownException(new Win32Exception(31, "secret")));
        Check(unknown.Failure is { Error: "DriverOutcomeUnknown", Win32Error: 31 }, "known wrapper exposes only safe inner numeric error");
        var timeout = new WorkerStartupDiagnostic(); timeout.Run(WorkerStartupPhase.Stage, () => true); timeout.Capture(new TimeoutException("secret"));
        Check(timeout.Failure is { Phase: "Stage", Error: "Timeout" }, "deadline can capture current native phase without inspecting native locks");

        Guid run = Guid.NewGuid(); var failure = timeout.Failure!;
        var observation = new BrokerWorkerObservation("unknown", run, null, false, false, false, true, failure);
        ManagedBrokerWorker.ValidateObservation(observation, run);
        byte[] observationBytes = JsonSerializer.SerializeToUtf8Bytes(observation, ExperimentalBrokerStore.Json);
        Check(ExperimentalProtocol.Parse<BrokerWorkerObservation>(observationBytes).StartupFailure == failure, "existing private frame carries strict optional diagnostic");
        Reject(() => ManagedBrokerWorker.ValidateObservation(observation with { Kind = "ready", GateOpen = true, ControlPending = false, ObservedNativeRevision = 1 }, run), "diagnostic cannot authorize ready");
        Reject(() => ManagedBrokerWorker.ValidateObservation(observation with { StartupFailure = failure with { Phase = "arbitrary path" } }, run), "arbitrary phase labels rejected");
        Reject(() => ManagedBrokerWorker.ValidateObservation(observation with { StartupFailure = failure with { Error = "arbitrary message" } }, run), "arbitrary error labels rejected");
        var legacy = observation with { StartupFailure = null };
        Check(!JsonSerializer.Serialize(legacy, ExperimentalBrokerStore.Json).Contains("startupFailure") && ExperimentalProtocol.Parse<BrokerWorkerObservation>(JsonSerializer.SerializeToUtf8Bytes(legacy, ExperimentalBrokerStore.Json)).StartupFailure is null, "absent diagnostic retains original private frame shape");

        var intent = new PrivateWorkerRun("Winflux.Experimental.PrivateRun.v1", run, 17, 123, 60, config);
        byte[] originalIntent = JsonSerializer.SerializeToUtf8Bytes(intent, ExperimentalBrokerStore.Json);
        using var retained = new MemoryStream(); retained.Write(originalIntent);
        WorkerStartupDiagnostic.Preserve(retained, run, failure);
        byte[] withFailure = retained.ToArray();
        var restored = ExperimentalProtocol.Parse<PrivateWorkerRun>(withFailure);
        Check(restored.StartupFailure == failure && restored.RunId == run && JsonSerializer.Serialize(restored.Configuration, ExperimentalBrokerStore.Json) == JsonSerializer.Serialize(config, ExperimentalBrokerStore.Json), "existing run intent retains original identity/configuration and diagnostic");
        Check(withFailure.AsSpan(0, originalIntent.Length - 1).SequenceEqual(originalIntent.AsSpan(0, originalIntent.Length - 1)) && withFailure.Length - originalIntent.Length <= 512, "all original intent content retained with at most one bounded suffix");
        WorkerStartupDiagnostic.Preserve(retained, run, failure with { Phase = "Activate" });
        Check(retained.ToArray().SequenceEqual(withFailure), "retained diagnostic is first-only without history growth");
        Reject(() => WorkerStartupDiagnostic.Preserve(retained, Guid.NewGuid(), failure), "foreign run cannot modify retained intent");
        Check(retained.ToArray().SequenceEqual(withFailure), "foreign-run rejection leaves bytes unchanged");
        Reject(() => WorkerStartupDiagnostic.Preserve(@"C:\untrusted\run.json", run, failure), "filesystem writer refuses alternate paths before any native ACL/file operation");

        var originalExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously); int published = 0, closed = 0;
        Task<bool> pending = WorkerObservationPump.RunAsync(run, () => Task.FromResult(observation), _ => published++, () => closed++, () => originalExit.Task, () => { }, true);
        Check(!pending.IsCompleted && published == 1 && closed == 1, "diagnostic Unknown still closes channel and retains original process wait");
        originalExit.SetResult(1);
        Check(!await pending, "diagnostic never converts Unknown to confirmed normal exit");
        Check(!JsonSerializer.Serialize(new ExperimentalState { State = ExperimentalRunState.Unknown, SavedRevision = 4, ReasonCode = "worker_outcome_unknown" }, ExperimentalBrokerStore.Json).Contains("startupFailure"), "public state contract has no new diagnostic field");
        Console.WriteLine($"ALL {passed} WORKER STARTUP DIAGNOSTIC CHECKS PASSED; fake transport, memory streams and observation pump only; no native/process/network/file writes.");
        return passed;
    }
    private sealed class Transport(DriverCommand failed) : IExperimentalDriverTransport
    {
        internal List<DriverCommand> Commands = [];
        public DriverTransportResult Exchange(byte[] request)
        {
            var command = (DriverCommand)BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(12)); Commands.Add(command);
            byte[] reply = new byte[72]; request.AsSpan(0, 48).CopyTo(reply);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8), 72);
            BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(32), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(40), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(48), command == failed ? 0xC000000Du : 0);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(52), failed == DriverCommand.Activate && command != DriverCommand.Query ? 1u : 0);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(56), 3);
            BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(64), failed == DriverCommand.Activate && command != DriverCommand.Query ? 1u : 0);
            return new(true, 0, reply, 72);
        }
        public void Dispose() { }
    }
}
