using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;
using Microsoft.Data.Sqlite;

internal static class BrokerRecoveryChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception("FAILED: " + name); passed++; Console.WriteLine("PASS " + name); }
        void Refuse(Action action, string reason)
        { string? actual = null; try { action(); } catch (BrokerRecoveryException e) { actual = e.Reason; } Check(actual == reason, "evidence refuses: " + reason); }
        const string owner = "S-1-5-21-101-202-303-1001";
        var config = new ExperimentalConfiguration
        {
            SchemaVersion = 2, Proxy = new() { Kind = ExperimentalProxyKind.HttpConnect, Ipv4 = "127.0.0.1", Port = 7890 },
            Rules = [new() { Executable = @"C:\WINDOWS\System32\curl.exe", Action = ExperimentalAction.Block }, new() { Executable = @"C:\WINDOWS\System32\WindowsPowerShell\v1.0\powershell.exe", Action = ExperimentalAction.Direct }],
            Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true }
        };
        Guid oldRun = Guid.NewGuid();
        var intent = new PrivateWorkerRun("Winflux.Experimental.PrivateRun.v1", oldRun, 17, 123, 60, config);
        BrokerRecovery.ValidateBroker(4, 17, 17, true);
        BrokerRecovery.ValidateOriginalBrokerIntent(intent, true, new(17,123));
        Check(true, "exact current SYSTEM broker and original owned intent generation match");
        Refuse(() => BrokerRecovery.ValidateBroker(1,17,17,true), "recovery_broker_identity_mismatch");
        Refuse(() => BrokerRecovery.ValidateBroker(4,18,17,true), "recovery_broker_identity_mismatch");
        Refuse(() => BrokerRecovery.ValidateBroker(4,17,17,false), "recovery_broker_identity_mismatch");
        Refuse(() => BrokerRecovery.ValidateOriginalBrokerIntent(intent, true, new(17,124)), "recovery_intent_broker_mismatch");
        Refuse(() => BrokerRecovery.ValidateOriginalBrokerIntent(intent, true, new(18,123)), "recovery_intent_broker_mismatch");
        BrokerRecovery.ValidateIntent(intent, oldRun, false, 4);
        BrokerRecovery.ValidateIntent(null, null, true, 4);
        BrokerRecovery.ValidateIntent(null, null, false, 1);
        Check(true, "same-broker owned driver and restart exact-intent proof supported; stopped needs no adoption");
        Refuse(() => BrokerRecovery.ValidateIntent(null, oldRun, false, 4), "recovery_driver_ownership_unproven");
        foreach (var bad in new[] { intent with { RunId = Guid.NewGuid() }, intent with { Schema = "other" }, intent with { BrokerProcessId = 0 }, intent with { BrokerCreationFileTime = 0 }, intent with { DurationSeconds = 0 }, intent with { Configuration = config with { SchemaVersion = 1 } } })
            Refuse(() => BrokerRecovery.ValidateIntent(bad, oldRun, false, 4), "recovery_intent_mismatch");
        Refuse(() => BrokerRecovery.ValidateIntent(intent, null, false, 4), "recovery_intent_mismatch");
        foreach (uint state in new uint[] { 0, 2, 3, 5 }) Refuse(() => BrokerRecovery.ValidateIntent(intent, oldRun, false, state), "recovery_driver_transitioning");
        var calls = new List<string>(); var nativeExit = Signal();
        Task native = BrokerRecovery.CompleteAsync(true, async () => { calls.Add("stop"); await nativeExit.Task; }, () => calls.Add("verify"), () => calls.Add("archive"));
        Check(!native.IsCompleted && calls.SequenceEqual(new[] { "stop" }), "pending original unload cannot verify/archive/claim stopped");
        nativeExit.SetResult(); await native;
        Check(calls.SequenceEqual(new[] { "stop", "verify", "archive", "verify" }), "one original stop followed by independent checks before and after archive");
        calls.Clear(); await BrokerRecovery.CompleteAsync(false, () => { calls.Add("unexpected stop"); return Task.CompletedTask; }, () => calls.Add("verify"), () => calls.Add("archive"));
        Check(calls.SequenceEqual(new[] { "verify", "archive", "verify" }), "already-stopped recovery never dispatches unload");

        string scratch = Path.GetFullPath(Path.Combine("tests", "AppRoute.Service.Tests", ".scratch"));
        string root = Path.Combine(scratch, "recovery-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        int databaseId = 0;
        ExperimentalBrokerStore Store(Guid? run = null, ExperimentalRunState phase = ExperimentalRunState.Unknown)
        {
            var store = new ExperimentalBrokerStore(Path.Combine(root, $"store-{++databaseId}.db")); store.BindOwner(owner);
            store.SaveState(new() { State = phase, SavedRevision = 4, SavedConfiguration = config, RunId = run, AppliedSavedRevision = run is null ? null : 4, ReasonCode = phase == ExperimentalRunState.Unknown ? "worker_outcome_unknown" : null });
            return store;
        }
        byte[] Request(string operation, object payload, Guid? id = null) => JsonSerializer.SerializeToUtf8Bytes(new ExperimentalRequest { Version = new(2,0), RequestId = id ?? Guid.NewGuid(), Operation = operation, Payload = JsonSerializer.SerializeToElement(payload, ExperimentalBrokerStore.Json) }, ExperimentalBrokerStore.Json);
        ExperimentalResponse Call(ExperimentalBroker broker, string operation, object payload) => broker.Handle(Request(operation, payload), owner);
        ExperimentalState State(ExperimentalBroker broker) => Call(broker, "get_state", new { }).Payload!.Value.Deserialize<ExperimentalState>(ExperimentalBrokerStore.Json)!;
        async Task<ExperimentalState> Running(ExperimentalBroker broker, Runtime runtime)
        { await runtime.Launched.Task.WaitAsync(TimeSpan.FromSeconds(5)); await runtime.Child!.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); return State(broker); }
        try
        {
            foreach (Guid? run in new Guid?[] { oldRun, null })
            {
                var store = Store(run); var runtime = new Runtime(); var queue = new Queue(); var broker = new ExperimentalBroker(owner, store, runtime, dispatchRuntime: queue.Dispatch);
                Check(Call(broker, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 4, Configuration = config }).Error?.Code == "outcome_unknown", "Unknown still forbids Save");
                Check(Call(broker, "stop", new ExperimentalStopPayload { RunId = run is null ? oldRun : null }).Error?.Code == "run_conflict", "Stop must exactly match observed nullable RunId");
                Check(Call(broker, "stop", new ExperimentalStopPayload { RunId = Guid.Empty }).Error?.Code == "invalid_request", "empty GUID remains invalid");
                Check(Call(broker, "stop", new { }).Error?.Code == "invalid_request", "missing nullable runId remains invalid");
                Check(Call(broker, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 3, DurationSeconds = 60 }).Error?.Code == "revision_conflict", "Unknown Start checks saved revision before recovery");
                byte[] stop = Request("stop", new ExperimentalStopPayload { RunId = run });
                var accepted = broker.Handle(stop, owner);
                Check(accepted.Success && accepted.Payload!.Value.Deserialize<ExperimentalAccepted>(ExperimentalBrokerStore.Json)!.RunId != Guid.Empty && store.Read().ReasonCode == "recovery_stop_requested" && runtime.Recoveries == 0, "Stop accepted durably before asynchronous recovery, including null-state acknowledgment");
                Check(broker.Handle(stop, owner).Success && queue.Count == 1, "accepted Stop replay cannot redispatch recovery");
                Check(broker.Handle(stop, "S-1-5-18").Error?.Code == "unauthorized", "recovery replay remains owner isolated");
                Task completion = queue.Execute(); await runtime.RecoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(State(broker).State == ExperimentalRunState.Unknown && runtime.Loads == 0 && runtime.Recoveries == 1, "pending recovery stays Unknown and cannot launch");
                Check(Call(broker, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 4, DurationSeconds = 60 }).Error?.Code == "run_conflict", "concurrent Start cannot create duplicate recovery/worker");
                runtime.RecoveryVerified.SetResult(); await completion.WaitAsync(TimeSpan.FromSeconds(5));
                var stopped = State(broker);
                Check(stopped.State == ExperimentalRunState.Stopped && stopped.ReasonCode == "recovery_verified_stopped" && stopped.RunId == run && stopped.SavedRevision == 4 && JsonSerializer.Serialize(stopped.SavedConfiguration, ExperimentalBrokerStore.Json) == JsonSerializer.Serialize(config, ExperimentalBrokerStore.Json), "only verified recovery stops; configuration/revision/old correlation preserved");
                Check(broker.Handle(stop, owner).Success && runtime.Recoveries == 1, "late replay remains same acknowledgment without new work");
                // Ordinary Start/Ready/Stop still uses the existing lifecycle after recovery.
                var start = Call(broker, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 4, DurationSeconds = 60 });
                Task normal = queue.Execute(); var running = await Running(broker, runtime);
                Check(start.Success && running.State == ExperimentalRunState.Running && runtime.Loads == 1 && runtime.Launches == 1, "normal fresh Start becomes Running only on actual fake ready after verification");
                Check(Call(broker, "stop", new ExperimentalStopPayload { RunId = running.RunId }).Success, "normal exact new-run Stop remains accepted");
                await normal.WaitAsync(TimeSpan.FromSeconds(5));
                Check(State(broker).State == ExperimentalRunState.Stopped && runtime.Unloads == 1 && runtime.Child!.Disposed, "normal Stop still requires original terminal/exit and one owned unload");
                await broker.ShutdownAsync();
            }
            foreach (bool cancelRestart in new[] { false, true })
            {
                var store = Store(oldRun); var runtime = new Runtime(); var queue = new Queue(); var broker = new ExperimentalBroker(owner, store, runtime, dispatchRuntime: queue.Dispatch);
                byte[] start = Request("start", new ExperimentalStartPayload { ExpectedSavedRevision = 4, DurationSeconds = 60 });
                var response = broker.Handle(start, owner); Guid replacement = response.Payload!.Value.Deserialize<ExperimentalAccepted>(ExperimentalBrokerStore.Json)!.RunId;
                Check(response.Success && replacement != oldRun && store.Read().RunId == oldRun && store.Read().ReasonCode == "recovery_start_requested" && queue.Count == 1, "Unknown Start records accepted new ID while keeping old observed identity during cleanup");
                Check(broker.Handle(start, owner).Success && queue.Count == 1, "Unknown Start replay never queues duplicate replacement");
                if (cancelRestart) Check(Call(broker, "stop", new ExperimentalStopPayload { RunId = oldRun }).Success, "overlapping Stop accepts observed old ID and cancels queued Start");
                Task completion = queue.Execute(); await runtime.RecoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(State(broker).State == ExperimentalRunState.Unknown && runtime.Loads == 0, "accepted restart cannot activate before recovery proof");
                runtime.RecoveryVerified.SetResult();
                if (cancelRestart)
                {
                    await completion.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(State(broker).State == ExperimentalRunState.Stopped && runtime.Loads == 0 && runtime.Launches == 0, "Stop priority prevents queued replacement entirely");
                }
                else
                {
                    var running = await Running(broker, runtime);
                    Check(running.RunId == replacement && running.State == ExperimentalRunState.Running && runtime.Recoveries == 1 && runtime.Loads == 1 && running.SavedRevision == 4, "verified Unknown restart creates exactly the accepted new run and preserves draft");
                    Call(broker, "stop", new ExperimentalStopPayload { RunId = replacement }); await completion.WaitAsync(TimeSpan.FromSeconds(5));
                }
                await broker.ShutdownAsync();
            }
            // Same broker: preserve its still-pending original worker and queue cleanup behind it.
            {
                var store = Store(null, ExperimentalRunState.Idle); var runtime = new Runtime { HoldOriginalStop = true }; var queue = new Queue(); var broker = new ExperimentalBroker(owner, store, runtime, dispatchRuntime: queue.Dispatch);
                Call(broker, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 4, DurationSeconds = 60 }); Task original = queue.Execute(); var running = await Running(broker, runtime);
                runtime.Child!.Unknown();
                Check(Call(broker, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 4, DurationSeconds = 60 }).Success, "same broker accepts recovery Start while original worker retained");
                Task recovery = queue.Execute();
                Check(State(broker).ReasonCode == "recovery_waiting_original" && runtime.Recoveries == 0 && !original.IsCompleted && runtime.Loads == 1, "no recovery native checks/unload/replacement before original exit/disposal");
                Check(Call(broker, "stop", new ExperimentalStopPayload { RunId = running.RunId }).Success, "Stop takes priority while waiting for old original task");
                runtime.Child.ExitUnconfirmed(); await original.WaitAsync(TimeSpan.FromSeconds(5)); await runtime.RecoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(runtime.Child.Disposed && runtime.Recoveries == 1 && runtime.Loads == 1, "actual original completion/disposal precedes recovery entry");
                runtime.RecoveryVerified.SetResult(); await recovery.WaitAsync(TimeSpan.FromSeconds(5));
                Check(State(broker).State == ExperimentalRunState.Stopped && runtime.Launches == 1, "same-broker recovery verifies stopped without a replacement after overlapping Stop");
                await broker.ShutdownAsync();
            }
            // Restarting the broker retains accepted-request dedup and never auto-replays recovery.
            {
                var store = Store(oldRun); var queue = new Queue(); var runtime = new Runtime { MissingOwnershipProof = true }; var broker = new ExperimentalBroker(owner, store, runtime, dispatchRuntime: queue.Dispatch);
                Check(Call(broker, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 4, DurationSeconds = 60 }).Success, "Start can be accepted before local evidence is known");
                await queue.Execute().WaitAsync(TimeSpan.FromSeconds(5));
                Check(State(broker).State == ExperimentalRunState.Unknown && State(broker).ReasonCode == "recovery_driver_ownership_unproven" && runtime.Loads == 0 && runtime.Launches == 0 && store.Read().SavedRevision == 4, "failed fixed ownership evidence stays Unknown with specific reason and no replacement/config loss");
                await broker.ShutdownAsync();
            }
            {
                var store = Store(oldRun); var queue = new Queue(); var runtime = new Runtime(); var broker = new ExperimentalBroker(owner, store, runtime, dispatchRuntime: queue.Dispatch);
                byte[] request = Request("start", new ExperimentalStartPayload { ExpectedSavedRevision = 4, DurationSeconds = 60 }); broker.Handle(request, owner);
                var afterRestart = new Runtime(); var reopened = new ExperimentalBroker(owner, store, afterRestart);
                Check(reopened.Handle(request, owner).Success && afterRestart.Recoveries == 0 && afterRestart.Loads == 0 && State(reopened).State == ExperimentalRunState.Unknown, "restart keeps accepted dedup but does not replay recovery/new run");
            }
            // Bounded original-intent history remains inside DB, not runtime layout.
            {
                string runtimeDirectory = Path.Combine(root, "runtime"); Directory.CreateDirectory(runtimeDirectory);
                string path = Path.Combine(runtimeDirectory, "experiment.db"); var store = new ExperimentalBrokerStore(path); store.BindOwner(owner);
                var saved = new ExperimentalState { State = ExperimentalRunState.Unknown, SavedRevision = 4, SavedConfiguration = config, RunId = oldRun, AppliedSavedRevision = 4 };
                store.SaveState(saved);
                for (int i = 0; i < 18; i++) { Guid run = Guid.NewGuid(); store.ArchiveRecoveryIntent(run, JsonSerializer.SerializeToUtf8Bytes(intent with { RunId = run }, ExperimentalBrokerStore.Json)); }
                Check(JsonSerializer.Serialize(store.Read(), ExperimentalBrokerStore.Json) == JsonSerializer.Serialize(saved, ExperimentalBrokerStore.Json), "archiving preserves all SQLite saved state/config/revision bytes semantically");
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM recovery_intents";
                Check((long)cmd.ExecuteScalar()! == 16, "history is bounded to 16 original private intents");
                Check(Directory.GetFiles(runtimeDirectory).Length == 1 && !Directory.EnumerateDirectories(runtimeDirectory).Any(), "recovery history adds no runtime files/subdirectories/sidecars");
                db.Close();
                store.SaveState(saved with { State = ExperimentalRunState.Stopped });
                Check(QuiescenceRuntimeReader.Read(runtimeDirectory, owner, (_, _) => { }).PersistedState == "Stopped", "bounded SQLite history does not prevent existing exact-layout quiescence reader");
            }
        }
        finally
        {
            if (!Path.GetFullPath(root).StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            string runtimeDirectory = Path.Combine(root, "runtime");
            if (Directory.Exists(runtimeDirectory)) { foreach (string file in Directory.GetFiles(runtimeDirectory)) File.Delete(file); Directory.Delete(runtimeDirectory); }
            foreach (string file in Directory.GetFiles(root)) File.Delete(file); Directory.Delete(root);
        }
        Console.WriteLine($"ALL {passed} BROKER RECOVERY CHECKS PASSED; fake runtime/worker/evidence and project-local SQLite only; no native/process/device/network operations.");
        return passed;
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Queue
    {
        private readonly System.Collections.Generic.Queue<(Func<Task> Work, TaskCompletionSource Done)> entries = new();
        internal int Count => entries.Count;
        internal Task Dispatch(Func<Task> work) { var done = Signal(); entries.Enqueue((work, done)); return done.Task; }
        internal async Task Execute() { var next = entries.Dequeue(); try { await next.Work(); next.Done.SetResult(); } catch (Exception e) { next.Done.SetException(e); throw; } }
    }
    private sealed class Runtime : IBrokerRuntime
    {
        internal int Loads, Launches, Unloads, Recoveries;
        internal bool HoldOriginalStop;
        internal bool MissingOwnershipProof;
        internal TaskCompletionSource RecoveryEntered = Signal(), RecoveryVerified = Signal(), Launched = Signal();
        internal Child? Child;
        public Task<bool> HasUnknownExistingObjectsAsync() => Task.FromResult(false);
        public Task LoadFreshDriverAsync() { Interlocked.Increment(ref Loads); return Task.CompletedTask; }
        public Task UnloadOwnedDriverAsync() { Interlocked.Increment(ref Unloads); return Task.CompletedTask; }
        public async Task RecoverAsync(ExperimentalState target)
        { Interlocked.Increment(ref Recoveries); RecoveryEntered.SetResult(); if (MissingOwnershipProof) BrokerRecovery.ValidateIntent(null, target.RunId, false, 4); await RecoveryVerified.Task; }
        public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start, Action<BrokerWorkerObservation> observe, CancellationToken beforeLaunch)
        { beforeLaunch.ThrowIfCancellationRequested(); Interlocked.Increment(ref Launches); Child = new(start.RunId, observe, HoldOriginalStop); Launched.SetResult(); return Task.FromResult<IBrokerWorker>(Child); }
    }
    private sealed class Child(Guid run, Action<BrokerWorkerObservation> observe, bool hold) : IBrokerWorker
    {
        private readonly TaskCompletionSource exit = Signal();
        internal TaskCompletionSource Ready = Signal();
        internal bool Disposed;
        public Task Completion => exit.Task;
        public Task FirstObservation => Ready.Task;
        public bool ConfirmedNormalExit { get; private set; }
        public Task AuthorizeStartAsync(Guid id, CancellationToken beforeLaunch)
        { beforeLaunch.ThrowIfCancellationRequested(); if (id != run) throw new Exception(); observe(new("ready", run, 1, true, false, false, false)); Ready.TrySetResult(); return Task.CompletedTask; }
        public Task SendStopAsync(Guid id)
        { if (id != run) throw new Exception(); if (!hold) { ConfirmedNormalExit = true; observe(new("terminal", run, 1, false, true, true, false)); exit.TrySetResult(); } return Task.CompletedTask; }
        internal void Unknown() => observe(new("unknown", run, null, false, false, true, true));
        internal void ExitUnconfirmed() => exit.TrySetResult();
        public async ValueTask DisposeAsync() { await exit.Task; Disposed = true; }
    }
}
