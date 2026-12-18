using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;
using Microsoft.Data.Sqlite;

internal static class ExperimentalBrokerChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception("FAILED: " + name); passed++; Console.WriteLine("PASS " + name); }
        void Reject(Action action, string name) { bool denied = false; try { action(); } catch (Exception e) when (e is UnauthorizedAccessException or InvalidDataException or JsonException) { denied = true; } Check(denied, name); }
        const string owner = "S-1-5-21-101-202-303-1001";
        var config = new ExperimentalConfiguration { SchemaVersion = ExperimentalProtocol.SchemaVersion, Proxy = new() { Kind = ExperimentalProxyKind.Socks5, Ipv4 = "127.0.0.1", Port = 1080 }, Rules = [new() { Executable = @"C:\Fixtures\a.exe", Action = ExperimentalAction.Proxy }], Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true } };
        ExperimentalRequest Request(string operation, object payload, Guid? id = null) => new() { Version = new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor), RequestId = id ?? Guid.NewGuid(), Operation = operation, Payload = JsonSerializer.SerializeToElement(payload, ExperimentalBrokerStore.Json) };
        byte[] Bytes(ExperimentalRequest request) => JsonSerializer.SerializeToUtf8Bytes(request, ExperimentalBrokerStore.Json);
        ExperimentalResponse Call(ExperimentalBroker broker, string operation, object payload) => broker.Handle(Bytes(Request(operation, payload)), owner);
        ExperimentalState State(ExperimentalBroker broker)
        {
            var state = Call(broker, "get_state", new { }).Payload!.Value.Deserialize<ExperimentalState>(ExperimentalBrokerStore.Json)!;
            if (ExperimentalValidation.ValidateState(state).Count != 0) throw new Exception("Invalid published state."); return state;
        }
        async Task Until(Func<bool> predicate)
        { using var timeout = new CancellationTokenSource(4000); while (!predicate()) await Task.Delay(10, timeout.Token); }
        string root = Path.GetFullPath(Path.Combine("tests", "AppRoute.Service.Tests", ".scratch", "broker-" + Guid.NewGuid())); Directory.CreateDirectory(root);
        int storeId = 0;
        ExperimentalBrokerStore Store() => new(Path.Combine(root, $"experiment-{++storeId}.db"));
        try
        {
            BrokerInstallation.ValidateAcl("S-1-5-18", true, [("S-1-5-18", AccessControlType.Allow, FileSystemRights.FullControl), ("S-1-5-32-544", AccessControlType.Allow, FileSystemRights.FullControl), (owner, AccessControlType.Allow, FileSystemRights.ReadAndExecute)]);
            Check(true, "owner may be admin-group user; protected object owner/writers remain SYSTEM/Admins");
            Reject(() => BrokerInstallation.ValidateAcl(owner, true, []), "user NTFS ownership rejected even with read-only ACE");
            Reject(() => BrokerInstallation.ValidateAcl("S-1-5-18", true, [(owner, AccessControlType.Allow, FileSystemRights.ChangePermissions)]), "GUI WRITE_DAC rejected");
            Reject(() => BrokerInstallation.ValidateAcl("S-1-5-18", false, []), "unprotected code ACL rejected");
            byte[] originalAcl;
            var raw = new RawSecurityDescriptor("O:SYG:SYD:(D;;0x1;;;WD)(A;;GA;;;SY)(A;;GA;;;BA)");
            originalAcl = new byte[raw.BinaryLength]; raw.GetBinaryForm(originalAcl, 0);
            foreach (int mask in new[] { BrokerOwnerInspection.ProcessMask, BrokerOwnerInspection.TokenMask })
            {
                var granted = new RawSecurityDescriptor(BrokerOwnerInspection.AddReadGrant(originalAcl, owner, mask), 0);
                var oldDacl = raw.DiscretionaryAcl!; var newDacl = granted.DiscretionaryAcl!;
                bool preserved = oldDacl.Count + 1 == newDacl.Count;
                for (int i = 0; i < oldDacl.Count; i++)
                {
                    byte[] oldAce = new byte[oldDacl[i].BinaryLength], newAce = new byte[newDacl[i].BinaryLength]; oldDacl[i].GetBinaryForm(oldAce, 0); newDacl[i].GetBinaryForm(newAce, 0); preserved &= oldAce.SequenceEqual(newAce);
                }
                Check(preserved && newDacl[newDacl.Count - 1] is CommonAce ace && ace.SecurityIdentifier.Value == owner && ace.AccessMask == mask, "self descriptor grants exact owner/mask and preserves every original ACE");
            }
            Reject(() => BrokerOwnerInspection.AddReadGrant(originalAcl, owner, 0xF01FF), "process/token broad access masks cannot be requested");
            Reject(() => BrokerOwnerInspection.AddReadGrant(originalAcl, "S-1-1-0", 8), "self grant cannot target Everyone/Users");
            var nullRaw = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent | ControlFlags.SelfRelative, null, null, null, null); byte[] nullAcl = new byte[nullRaw.BinaryLength]; nullRaw.GetBinaryForm(nullAcl, 0);
            Reject(() => BrokerOwnerInspection.AddReadGrant(nullAcl, owner, 8), "null existing DACL refused");
            var failedAcl = new FakeAcl(originalAcl) { FailTokenWrite = true }; bool pipeReady = false;
            try { BrokerOwnerInspection.Enable(owner, failedAcl); pipeReady = true; } catch (IOException) { }
            Check(!pipeReady && failedAcl.ProcessWrites == 1 && failedAcl.TokenWrites == 1, "self grant failure prevents pipe readiness; no default-DACL/other-object writes");
            var store = Store(); var runtime = new FakeRuntime(); var broker = new ExperimentalBroker(owner, store, runtime);
            await broker.InitializeAsync();
            var get = Request("get_state", new { });
            Check(ExperimentalValidation.ValidateResponse(broker.Handle(Bytes(get), owner), get.RequestId).Count == 0, "broker emits current v2 response envelope");
            Check(broker.Handle(Bytes(get with { Version = new(1, 0) }), owner).Error?.Code == ExperimentalProtocol.UnsupportedVersion, "old experimental protocol refused explicitly");
            var schemaSave = Request("save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config });
            string currentJson = Encoding.UTF8.GetString(Bytes(schemaSave));
            foreach (string bad in new[] { currentJson.Replace("\"kind\":\"Socks5\",", ""), currentJson.Replace("\"Socks5\"", "\"socks5\""), currentJson.Replace("\"Socks5\"", "9"), currentJson.Replace("\"schemaVersion\":2", "\"schemaVersion\":1") })
                Check(broker.Handle(Encoding.UTF8.GetBytes(bad), owner).Error?.Code == ExperimentalProtocol.InvalidRequest && State(broker).SavedRevision == 0, "broker requires schema2 and mandatory exact proxy kind without writes");
            foreach (int oldFormat in new[] { 0, 1, 2, 3 })
            {
                string oldPath = Path.Combine(root, $"old-{oldFormat}.db");
                if (oldFormat is 0 or 1)
                {
                    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = oldPath, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand();
                    cmd.CommandText = "CREATE TABLE experiment(id INTEGER PRIMARY KEY,state TEXT); INSERT INTO experiment VALUES(1,'{}');";
                    if (oldFormat == 1) cmd.CommandText += "CREATE TABLE experimental_format(id INTEGER PRIMARY KEY,protocol_major INTEGER,protocol_minor INTEGER,configuration_schema INTEGER); INSERT INTO experimental_format VALUES(1,1,0,1);";
                    cmd.ExecuteNonQuery();
                }
                else
                {
                    var prior = new ExperimentalBrokerStore(oldPath); prior.BindOwner(owner);
                    if (oldFormat == 2) prior.SaveState(new() { State = ExperimentalRunState.Idle, SavedRevision = 1, SavedConfiguration = config with { SchemaVersion = 1 } });
                    else
                    {
                        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = oldPath, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand();
                        cmd.CommandText = "UPDATE experiment SET state=$state"; cmd.Parameters.AddWithValue("$state", JsonSerializer.Serialize(new ExperimentalState { State = ExperimentalRunState.Idle, SavedRevision = 1, SavedConfiguration = config }, ExperimentalBrokerStore.Json).Replace("\"kind\":\"Socks5\",", "")); cmd.ExecuteNonQuery();
                    }
                }
                byte[] oldBytes = File.ReadAllBytes(oldPath); var refusedRuntime = new FakeRuntime();
                var refused = new ExperimentalBroker(owner, new(oldPath), refusedRuntime); await refused.InitializeAsync();
                Check(State(refused) is { State: ExperimentalRunState.Unavailable, ReasonCode: "experimental_store_incompatible" } && Call(refused, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config }).Error?.Code == ExperimentalProtocol.Unavailable, "old/missing-format/schema/kind store unavailable without migration");
                await refused.ShutdownAsync();
                Check(File.ReadAllBytes(oldPath).SequenceEqual(oldBytes) && Directory.GetFiles(root, "old-*db-*").Length == 0 && refusedRuntime.Loads == 0, "refused store bytes unchanged; no sidecars or runtime work");
            }
            Check(broker.Handle(Bytes(Request("get_state", new { })), "S-1-5-18").Error?.Code == "unauthorized", "authenticated nonowner SID denied; SYSTEM not substituted for installation owner");
            var save = Request("save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config });
            Check(broker.Handle(Bytes(save), owner).Success && State(broker).SavedRevision == 1, "independent experimental save persists revision");
            Check(broker.Handle(Bytes(save), owner).Success && State(broker).SavedRevision == 1, "save dedup does not duplicate writes");
            Check(broker.Handle(Bytes(save with { Payload = JsonSerializer.SerializeToElement(new ExperimentalSavePayload { ExpectedSavedRevision = 1, Configuration = config }, ExperimentalBrokerStore.Json) }), owner).Error?.Code == "request_id_conflict", "same ID different body rejected");
            Check(Call(broker, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config }).Error?.Code == "revision_conflict", "save revision conflict preserves draft");
            string extra = Encoding.UTF8.GetString(Bytes(save)).TrimEnd('}') + ",\"ownerSid\":\"spoof\"}";
            Check(broker.Handle(Encoding.UTF8.GetBytes(extra), owner).Error?.Code == "invalid_request", "client owner SID and unknown fields rejected");
            Check(Call(broker, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 1, Configuration = config with { Rules = [new() { Executable = @"C:\a\..\b.exe", Action = ExperimentalAction.Proxy }] } }).Error?.Code == "invalid_request", "path aliases rejected without native execution");
            var start = Request("start", new ExperimentalStartPayload { ExpectedSavedRevision = 1, DurationSeconds = 120 });
            Guid run = broker.Handle(Bytes(start), owner).Payload!.Value.Deserialize<ExperimentalAccepted>(ExperimentalBrokerStore.Json)!.RunId;
            await Until(() => runtime.Workers.Count == 1); var worker = runtime.Workers[0];
            Check(broker.Handle(Bytes(start), owner).Payload!.Value.Deserialize<ExperimentalAccepted>(ExperimentalBrokerStore.Json)!.RunId == run && runtime.Loads == 1, "accepted start dedup never redispatches");
            Check(Call(broker, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 1, Configuration = config with { Proxy = config.Proxy with { Port = 1081 } } }).Success && runtime.Starts[0].Configuration.Proxy.Port == 1080 && State(broker).AppliedSavedRevision == 1, "running draft save never changes immutable run snapshot");
            worker.Ready(7); await Until(() => State(broker).State == ExperimentalRunState.Running);
            Check(State(broker) is { SavedRevision: 2, AppliedSavedRevision: 1, ObservedNativeRevision: 7 }, "worker native observation independent of saved/applied revisions");
            Check(Call(broker, "stop", new ExperimentalStopPayload { RunId = Guid.NewGuid() }).Error?.Code == "run_conflict" && worker.StopCount == 0, "expired runId cannot stop current worker");
            Check(Call(broker, "stop", new ExperimentalStopPayload { RunId = run }).Success, "exact run stop promptly accepted");
            worker.NormalExit(); await Until(() => worker.Disposed); Check(runtime.Unloads == 1 && State(broker).State == ExperimentalRunState.Stopped, "confirmed terminal/exact worker exit allows one owned unload");
            Check(Call(broker, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 2, DurationSeconds = 1 }).Success, "new run accepted after normal cleanup");
            await Until(() => runtime.Workers.Count == 2); runtime.Workers[1].Ready(1); runtime.Workers[1].NormalExit(); await Until(() => runtime.Workers[1].Disposed); await broker.ShutdownAsync();
            Check(runtime.Loads == 2 && runtime.Unloads == 2, "each confirmed new session uses fresh load/unload");
            var restart = new ExperimentalBroker(owner, store, new FakeRuntime());
            Check(restart.Handle(Bytes(save), owner).Success && State(restart).SavedRevision == 2, "saved configuration/revision/dedup recover across restart");
            string httpPath = Path.Combine(root, "http-v2.db"); var http = new ExperimentalBroker(owner, new(httpPath), new FakeRuntime());
            Check(Call(http, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config with { Proxy = config.Proxy with { Kind = ExperimentalProxyKind.HttpConnect } } }).Success, "v2 HTTP configuration persists");
            var httpRestart = new ExperimentalBroker(owner, new(httpPath), new FakeRuntime());
            Check(State(httpRestart).SavedConfiguration?.Proxy.Kind == ExperimentalProxyKind.HttpConnect, "new store object restart preserves explicit HTTP kind");

            var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); Func<Task>? scheduled = null;
            var beforeRuntime = new FakeRuntime(); var before = new ExperimentalBroker(owner, Store(), beforeRuntime, dispatchRuntime: callback => { scheduled = callback; return queued.Task; });
            Call(before, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config });
            Guid preRun = Call(before, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 1, DurationSeconds = 1 }).Payload!.Value.Deserialize<ExperimentalAccepted>(ExperimentalBrokerStore.Json)!.RunId;
            Call(before, "stop", new ExperimentalStopPayload { RunId = preRun }); await scheduled!(); queued.SetResult(); await before.ShutdownAsync();
            Check(beforeRuntime.Loads == 0 && beforeRuntime.Workers.Count == 0 && State(before).State == ExperimentalRunState.Stopped, "stop before queued dispatch touches no native/worker objects");

            foreach (bool uncertain in new[] { false, true })
            {
                var loading = new FakeRuntime { BlockLoad = true }; var pending = new ExperimentalBroker(owner, Store(), loading, uncertain ? TimeSpan.FromMilliseconds(80) : TimeSpan.FromSeconds(3));
                Call(pending, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config });
                Guid pendingRun = Call(pending, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 1, DurationSeconds = 1 }).Payload!.Value.Deserialize<ExperimentalAccepted>(ExperimentalBrokerStore.Json)!.RunId;
                await loading.Entered.Task;
                try
                {
                    if (uncertain) await Until(() => State(pending).ReasonCode == "driver_load_slow"); else Call(pending, "stop", new ExperimentalStopPayload { RunId = pendingRun });
                    Task shutdown = pending.ShutdownAsync(); Check(!shutdown.IsCompleted && loading.Unloads == 0 && loading.Workers.Count == 0, "blocked original load retained without premature unload/worker");
                    using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
                    Task server = Task.Run(async () => { using var peer = await listener.AcceptTcpClientAsync(); byte[] frame = await WireProtocol.ReadFrameAsync(peer.GetStream(), default); await BrokerPrivateFrames.WriteAsync(peer.GetStream(), pending.Handle(frame, owner)); });
                    using var client = new TcpClient(); await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint); var watch = Stopwatch.StartNew();
                    await BrokerPrivateFrames.WriteAsync(client.GetStream(), Request("get_state", new { }));
                    var response = await BrokerPrivateFrames.ReadAsync<ExperimentalResponse>(client.GetStream()).WaitAsync(TimeSpan.FromSeconds(2)); await server;
                    Check(response.Success && watch.Elapsed < TimeSpan.FromSeconds(2), "framed state response responsive while original fake control is blocked");
                    if (uncertain) Check(Call(pending, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 1, Configuration = config }).Error?.Code == "unavailable", "shutdown rejects mutations while retaining slow original load");
                    loading.Release.SetResult(); await shutdown;
                    Check(loading.Workers.Count == 0 && loading.Unloads == 1, "known late load plus requested stop unloads only owned driver, never launches worker");
                }
                finally { loading.Release.TrySetResult(); await pending.ShutdownAsync(); }
            }
            var unknownStore = Store(); var original = new ExperimentalBroker(owner, unknownStore, new FakeRuntime(), dispatchRuntime: _ => Task.CompletedTask);
            Call(original, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config }); var oldStart = Request("start", new ExperimentalStartPayload { ExpectedSavedRevision = 1, DurationSeconds = 1 }); original.Handle(Bytes(oldStart), owner);
            var recoveredRuntime = new FakeRuntime(); var recovered = new ExperimentalBroker(owner, unknownStore, recoveredRuntime); await recovered.InitializeAsync();
            Check(State(recovered).State == ExperimentalRunState.Unknown && recovered.Handle(Bytes(oldStart), owner).Success && recoveredRuntime.Loads == 0, "restart retains dedup but quarantines runtime intent without replay");
            var existingRuntime = new FakeRuntime { Existing = true }; var existing = new ExperimentalBroker(owner, Store(), existingRuntime); await existing.InitializeAsync();
            Check(State(existing).State == ExperimentalRunState.Unknown && existingRuntime.Unloads == 0 && existingRuntime.Loads == 0, "existing unknown driver/worker never adopted/unloaded");

            foreach (bool blockLaunch in new[] { false, true })
            {
                bool failStateWrites = false;
                int failedStateWrites = 0;
                var failingStore = new ExperimentalBrokerStore(Path.Combine(root, $"failed-state-{blockLaunch}.db"), () => { if (failStateWrites) { Interlocked.Increment(ref failedStateWrites); throw new IOException("injected state persistence failure"); } });
                var retained = new FakeRuntime { BlockLoad = !blockLaunch, BlockLaunch = blockLaunch };
                var retainedBroker = new ExperimentalBroker(owner, failingStore, retained, TimeSpan.FromMilliseconds(80));
                Call(retainedBroker, "save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config });
                Call(retainedBroker, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 1, DurationSeconds = 1 });
                if (blockLaunch) await retained.LaunchEntered.Task; else await retained.Entered.Task;
                failStateWrites = true;
                Task shutdown;
                if (blockLaunch) shutdown = retainedBroker.ShutdownAsync(); // Fails the Starting->Stopping DB write before capturing/awaiting original launch.
                else { await Until(() => State(retainedBroker).State == ExperimentalRunState.Unknown); shutdown = retainedBroker.ShutdownAsync(); }
                try
                {
                    Check(!shutdown.IsCompleted && State(retainedBroker).State == ExperimentalRunState.Unknown && retained.Unloads == 0,
                        "state-write failure cannot bypass shutdown's original load/launch wait");
                    Check(Call(retainedBroker, "start", new ExperimentalStartPayload { ExpectedSavedRevision = 1, DurationSeconds = 1 }).Error?.Code == "unavailable" && retained.Loads == 1,
                        "shutdown after failed persistence refuses new recovery/start and retains original work");
                    if (blockLaunch)
                    {
                        Check(Volatile.Read(ref failedStateWrites) >= 1 && !shutdown.IsCompleted && !retained.Workers[0].Disposed, "launch remains retained after failed shutdown publication; progress cannot clear real Unknown");
                        var originalChild = retained.Workers[0]; retained.LaunchRelease.SetResult();
                        await Until(() => originalChild.StopCount > 0);
                        Check(!shutdown.IsCompleted && !originalChild.Disposed, "late original child retained after failed timeout/shutdown publication until true exit");
                        originalChild.FinishUnconfirmed(); await shutdown;
                        Check(originalChild.Disposed && retained.Unloads == 0, "late original child exit observed without adopting or unloading Unknown");
                    }
                    else { retained.Release.SetResult(); await shutdown; Check(retained.Workers.Count == 0 && retained.Unloads == 0, "late load result remains Unknown after persistence failure"); }
                }
                finally
                {
                    retained.Release.TrySetResult(); retained.LaunchRelease.TrySetResult();
                    foreach (var child in retained.Workers) child.FinishUnconfirmed();
                    await retainedBroker.ShutdownAsync();
                }
            }

            Guid privateRun = Guid.NewGuid(); int stops = 0, unknowns = 0;
            foreach (Guid? target in new Guid?[] { privateRun, null, Guid.NewGuid() })
            {
                using var frame = new MemoryStream(); if (target is { } runId) await BrokerPrivateFrames.WriteAsync(frame, new WorkerCommand("stop", runId, null, null)); frame.Position = 0;
                await ManagedExperimentalWorker.ReadCooperativeStopAsync(frame, privateRun, () => stops++, () => { unknowns++; return Task.CompletedTask; });
            }
            Check(stops == 3 && unknowns == 1, "typed private stop/EOF close gate; stale private run marks Unknown");
            Reject(() => ManagedBrokerWorker.ValidateObservation(new("ready", privateRun, null, true, false, false, false), privateRun), "missing native observation never publishes Running");
            foreach (int failure in new[] { 1, 2, 3 })
            {
                var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously); bool waited = false; int publications = 0;
                Task<bool> pump = WorkerObservationPump.RunAsync(privateRun,
                    () => failure == 1 ? Task.FromException<BrokerWorkerObservation>(new IOException()) : Task.FromResult(new BrokerWorkerObservation("terminal", privateRun, 1, false, true, true, false)),
                    _ => { publications++; if (failure == 2) throw new IOException("fake DB failure"); },
                    () => { if (failure == 3) throw new IOException("fake stdin close failure"); },
                    () => { waited = true; return exit.Task; }, () => { }, true);
                Check(waited && !pump.IsCompleted, "parse/publication/close error cannot skip original worker exit wait");
                exit.SetResult(0); Check(!await pump && publications > 0, "unproven terminal/callback failure cannot confirm normal exit");
            }
            Check(await WorkerObservationPump.RunAsync(privateRun, () => Task.FromResult(new BrokerWorkerObservation("terminal", privateRun, 1, false, true, true, false)), _ => { }, () => { }, () => Task.FromResult(0), () => { }, true), "only complete terminal publication plus actual fake zero exit confirms normal");
            Console.WriteLine($"ALL {passed} BROKER CHECKS PASSED; device/worker/auth source are fakes; framed traffic loopback only.");
            return passed;
        }
        finally { Directory.Delete(root, true); }
    }
    private sealed class FakeRuntime : IBrokerRuntime
    {
        public bool Existing, BlockLoad, BlockLaunch; public int Loads, Unloads;
        public List<FakeWorker> Workers { get; } = []; public List<BrokerWorkerStart> Starts { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LaunchEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LaunchRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> HasUnknownExistingObjectsAsync() => Task.FromResult(Existing);
        public async Task LoadFreshDriverAsync() { Interlocked.Increment(ref Loads); Entered.TrySetResult(); if (BlockLoad) await Release.Task; }
        public async Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start, Action<BrokerWorkerObservation> observe, CancellationToken beforeLaunch)
        { beforeLaunch.ThrowIfCancellationRequested(); var worker = new FakeWorker(start.RunId, observe); Starts.Add(start); Workers.Add(worker); LaunchEntered.TrySetResult(); if (BlockLaunch) await LaunchRelease.Task; return worker; }
        public Task UnloadOwnedDriverAsync() { Interlocked.Increment(ref Unloads); return Task.CompletedTask; }
    }
    private sealed class FakeWorker(Guid run, Action<BrokerWorkerObservation> observe) : IBrokerWorker
    {
        private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously), first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => finished.Task; public Task FirstObservation => first.Task;
        public bool ConfirmedNormalExit { get; private set; } public int StopCount; public bool Disposed;
        public void Ready(long revision) { observe(new("ready", run, revision, true, false, false, false)); first.TrySetResult(); }
        public void NormalExit() { ConfirmedNormalExit = true; observe(new("terminal", run, 1, false, true, true, false)); first.TrySetResult(); finished.TrySetResult(); }
        public void FinishUnconfirmed() { first.TrySetResult(); finished.TrySetResult(); }
        public Task SendStopAsync(Guid runId) { if (runId != run) throw new Exception(); Interlocked.Increment(ref StopCount); return Task.CompletedTask; }
        public Task AuthorizeStartAsync(Guid runId, CancellationToken beforeLaunch) { beforeLaunch.ThrowIfCancellationRequested(); if (runId != run) throw new Exception(); return Task.CompletedTask; }
        public async ValueTask DisposeAsync() { await Completion; Disposed = true; }
    }
    private sealed class FakeAcl(byte[] original) : IBrokerSelfAcl
    {
        public bool FailTokenWrite; public int ProcessWrites, TokenWrites;
        public byte[] ReadProcess() => original.ToArray(); public byte[] ReadPrimaryToken() => original.ToArray();
        public void WriteProcess(byte[] descriptor) { ProcessWrites++; }
        public void WritePrimaryToken(byte[] descriptor) { TokenWrites++; if (FailTokenWrite) throw new IOException("fake security write failure"); }
        public void Dispose() { }
    }
}
