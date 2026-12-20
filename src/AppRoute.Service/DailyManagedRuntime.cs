using AppRoute.Contracts;
using System.Security.Principal;

namespace AppRoute.Service;

internal static class DailyModes
{
    internal const string Service = "--daily-broker-service", Worker = "--daily-managed-worker";
}
internal sealed record DailyPrivateRun(
    string Schema,
    Guid RunId,
    Guid InstanceId,
    uint BrokerProcessId,
    ulong BrokerCreationFileTime,
    int? DurationSeconds,
    long SavedRevision,
    DailyConfiguration Configuration);
internal sealed record DailyWorkerEvidence(Guid InstanceId, Guid PublicationId, long SavedRevision, int ListenerPort,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] uint? NativeCapabilities = null);
internal sealed record DailyRuntimeIdentity(Guid RunId, Guid InstanceId, Guid PublicationId, long SavedRevision, long NativeRevision, int ListenerPort);
internal interface IDailyRunRuntime : IDailyRuntime
{
    Task<DailyRuntimeIdentity> StartAsync(Guid run, long saved, DailyConfiguration configuration, int? duration);
    Task<bool> Completion
    {
        get;
    }
    Task<bool> VerifyStoppedAsync();
    Task<bool> RecoverAfterWorkerExitAsync() => Task.FromResult(false);
    string? CompletionReason => null;
    DailyStopTrace? StopDiagnostics => null;
}
// Trusted adapter proof for this exact original publication object; not a client-selectable mode.
internal interface IDailyAttributedRuntime : IDailyRunRuntime
{
    bool IsPublished(DailyPublication publication);
}

// Owns the original SCM load, fixed worker/process and unload tasks. No adoption or retry.
// Test seams supply the same lifecycle boundaries without SCM, SYSTEM or a device.
internal sealed class DailyManagedRuntime : IDailyRunRuntime
{
    private readonly IBrokerRuntime lifecycle;
    private readonly Func<DailyPrivateRun, Action<BrokerWorkerObservation>, CancellationToken, Task<IBrokerWorker>> launch;
    private readonly Action<DailyRuntimeIdentity> verifyJournal;
    private readonly Action<DailyRuntimeIdentity, DailyRuntimeIdentity> verifyTerminal;
    private readonly Func<ExperimentalHostProcessIdentity> readIdentity;
    private readonly Action verifyReleased;
    private readonly Func<Guid, DailyStopTrace> diagnosticsFactory;
    public DailyStopTrace? StopDiagnostics
    {
        get; private set;
    }
    private readonly object sync = new();
    private IBrokerWorker? worker;
    private DailyRuntimeIdentity? identity;
    private DateTimeOffset lastReady;
    private DailyPrivateRun? workerRun;
    private bool workerRecoveryAttempted;
    private uint? nativeCapabilities;
    private bool capabilityObserved;
    private Guid run, instance;
    private long saved;
    private bool begun, failed, stop, preWorkerCleanup;
    private Task<bool> completion = Task.FromResult(false);
    private readonly DailyPublicationServices? publications;
    private readonly DailyRecentConnections? recent;
    private DailyRelayReceiver? capture;
    private DailyPublication? prepared;
    private IBrokerWorker? preparedWorker;
    private ExperimentalHostProcessIdentity? preparedOwner;
    private DailyExpectedPublication? expected;
    private readonly HashSet<Guid> used = new();
    private readonly HashSet<DailyRuntimeIdentity> retired = new();
    internal DailyManagedRuntime(
        IBrokerRuntime lifecycle,
        Func<DailyPrivateRun, Action<BrokerWorkerObservation>, CancellationToken, Task<IBrokerWorker>> launch,
        Action<DailyRuntimeIdentity> verifyJournal,
        Action verifyReleased,
        Func<ExperimentalHostProcessIdentity>? readIdentity = null,
        Action<DailyRuntimeIdentity, DailyRuntimeIdentity>? verifyTerminal = null,
        Func<Guid, DailyStopTrace>? diagnosticsFactory = null,
        DailyPublicationServices? publications = null,
        DailyRecentConnections? recent = null)
    {
        this.recent = recent;
        this.publications = publications;
        this.lifecycle = lifecycle;
        this.launch = launch;
        this.verifyJournal = verifyJournal;
        this.verifyReleased = verifyReleased;
        this.readIdentity = readIdentity ?? ExperimentalHostProcessIdentity.ReadCurrent;
        this.verifyTerminal = verifyTerminal ?? ((value, _) => verifyJournal(value));
        this.diagnosticsFactory = diagnosticsFactory ?? (id => new DailyStopTrace(id));
    }
    internal static DailyManagedRuntime Windows(BrokerInstallation install, DailyStore store, DailyRecentConnections? recent = null)
    {
        var lifecycle = new WindowsBrokerRuntime(install);
        DailyManagedRuntime? runtime = null;
        runtime = new(lifecycle, (start, observe, token) => ManagedBrokerWorker.LaunchDaily(install, start, observe, token, runtime?.StopDiagnostics), store.VerifyReady, () =>
        {
            QuiescenceTrace? trace = null;
            try
            {
                if (runtime?.StopDiagnostics is { } diagnostic)
                    trace = new QuiescenceTrace(Guid.NewGuid(), stopDiagnostic: diagnostic);
            }
            catch { }
            var evidence = new WindowsQuiescenceProbe(trace).ObserveResiduals(
                new(
                install.OwnerSid, install.Root, install.Image, install.DriverImage, install.WorkerMutex,
                install.InstallMarkerSha256, install.ManifestSha256),
                1,
                1);
            DailyStopTrace.Call(runtime?.StopDiagnostics, DailyStopPhase.ReleaseValidation, () => ExperimentalQuiescence.ValidateResiduals(evidence));
        }, verifyTerminal: store.VerifyTerminal, diagnosticsFactory: id =>
        {
            var trace = new DailyStopTrace(id, DailyStopEventSource.Enqueue, signal: DailyStopEventSource.EmitSignal);
            lifecycle.StopDiagnostics = trace;
            return trace;
        }, publications: new(store, install.OwnerSid, WindowsDriverApplicationIds.Resolve), recent: recent);
        return runtime;
    }
    public bool IsNativeLinked => true; // Adapter identity only; health always requires the proof below.
    public bool FormalApplyVerified
    {
        get
        {
            lock (sync)
            {
                try
                {
                    return NativeGateVerified &&
                        nativeCapabilities == 15 && worker is IDailyPublicationWorker original &&
                        original.OriginalIdentity is { ProcessId: > 0, CreationFileTime: > 0 };
                }
                catch
                {
                    return false;
                }
            }
        }
    }
    public bool NativeGateVerified
    {
        get
        {
            lock (sync)
                return !failed &&
                    !stop &&
                    (expected is null || expected.Joined && !expected.Unknown) && identity is not null &&
                    worker is not null && !worker.Completion.IsCompleted &&
                    DateTimeOffset.UtcNow - lastReady < TimeSpan.FromSeconds(5);
        }
    }
    public Task<bool> Completion
    {
        get
        {
            lock (sync)
                return completion;
        }
    }
    public string? CompletionReason
    {
        get
        {
            lock (sync)
                return preWorkerCleanup ? (completion.IsCompletedSuccessfully && completion.Result ? "daily_pre_worker_cleaned" : "daily_pre_worker_cleanup_unconfirmed") : null;
        }
    }
    public async Task<bool> VerifyStoppedAsync()
    {
        try
        {
            if (await lifecycle.HasUnknownExistingObjectsAsync())
                return false;
            verifyReleased();
            return true;
        }
        catch
        {
            return false;
        }
    }
    public async Task<DailyRuntimeIdentity> StartAsync(Guid requestedRun, long revision, DailyConfiguration configuration, int? duration)
    {
        bool loadReturned = false, launchAttempted = false;
        lock (sync)
        {
            if (begun && (!completion.IsCompletedSuccessfully || !completion.Result))
                throw new IOException("Original daily run not reusable.");
            prepared = null;
            preparedWorker = null;
            preparedOwner = null;
            expected = null;
            used.Clear();
            retired.Clear();
            begun = true;
            failed = false;
            stop = false;
            preWorkerCleanup = false;
            worker = null;
            identity = null;
            nativeCapabilities = null;
            capabilityObserved = false;
            lastReady = default;
            completion = Task.FromResult(false);
            run = requestedRun;
            saved = revision;
            instance = Guid.NewGuid();
            capture = null;
            if (recent is not null)
            {
                recent.BeginRemote();
                try
                {
                    capture = new(run, instance, configuration, recent);
                }
                catch
                {
                    recent.RemoteFailure();
                }
            }
            workerRun = null;
            workerRecoveryAttempted = false;
            try
            {
                StopDiagnostics = diagnosticsFactory(run);
            }
            catch
            {
                StopDiagnostics = null;
            }
            StopDiagnostics?.Record(DailyStopPhase.Run, DailyStopResult.Observed);
        }
        try
        {
            if (await lifecycle.HasUnknownExistingObjectsAsync())
                throw new IOException("Existing native objects cannot be adopted.");
            await lifecycle.LoadFreshDriverAsync();
            loadReturned = true;
            lock (sync)
                if (stop)
                    throw new IOException("Stop before worker authorization.");
            var broker = readIdentity();
            var record = new DailyPrivateRun("Winflux.Daily.PrivateRun.v1", run, instance, broker.ProcessId, broker.CreationFileTime, duration, saved, configuration);
            launchAttempted = true;
            worker = await launch(record, Observe, CancellationToken.None);
            lock (sync)
            {
                workerRun = record;
                completion = FinishOriginalAsync(worker);
            }
            lock (sync)
                if (stop)
                    throw new IOException("Stop before worker authorization.");
            await worker.AuthorizeStartAsync(run, CancellationToken.None);
            await worker.FirstObservation;
            lock (sync)
            {
                if (!NativeGateVerified)
                    throw new IOException("No current trusted daily readiness proof.");
                return identity!;
            }
        }
        catch (Exception error)
        {
            StopDiagnostics?.Record(DailyStopPhase.Run, DailyStopResult.Fail, error: error);
            lock (sync)
            {
                failed = true;
                if (loadReturned && !launchAttempted)
                {
                    preWorkerCleanup = true;
                    completion = CleanupBeforeWorkerAsync(run, saved);
                }
            }
            if (worker is not null)
                try
                {
                    await worker.SendStopAsync(run);
                }
                catch { }
            throw;
        }
    }
    private async Task<bool> CleanupBeforeWorkerAsync(Guid originalRun, long originalSaved)
    {
        try
        {
            return await lifecycle.CleanupBeforeWorkerAsync(originalRun, originalSaved);
        }
        catch
        {
            return false;
        }
    }
    private void Observe(BrokerWorkerObservation message)
    {
        try
        {
            ObserveRuntime(message);
        }
        catch
        {
            capture?.Fail();
            throw;
        }
        try
        {
            if (worker is { } original)
                capture?.Receive(message, original);
            else
                capture?.Fail();
        }
        catch
        {
            capture?.Fail();
        }
    }
    private void ObserveRuntime(BrokerWorkerObservation message)
    {
        lock (sync)
        {
            try
            {
                if (message.Kind == "terminal")
                    StopDiagnostics?.Record(DailyStopPhase.WorkerTerminal, DailyStopResult.Observed, worker: message);
                ManagedBrokerWorker.ValidateObservation(message, run);
                if (message.Kind == "unknown")
                    throw new InvalidDataException();
                var proof = message.Daily ?? throw new InvalidDataException("Missing daily proof.");
                if (proof.NativeCapabilities is not (null or 7 or 15) || capabilityObserved && nativeCapabilities != proof.NativeCapabilities)
                    throw new InvalidDataException("Original worker capability pairing changed.");
                nativeCapabilities = proof.NativeCapabilities;
                capabilityObserved = true;
                if (proof.InstanceId != instance ||
                    proof.PublicationId == Guid.Empty || proof.ListenerPort is < 1 or > 65535 || message.ObservedNativeRevision is null)
                    throw new InvalidDataException("Different native run/instance/publication.");
                var current = new DailyRuntimeIdentity(run, instance, proof.PublicationId, proof.SavedRevision, message.ObservedNativeRevision.Value, proof.ListenerPort);
                if (message.Kind == "ready" && prepared is not null && !ReferenceEquals(prepared, expected?.Candidate) && current == identity)
                    return; // Acceptance/dispatch gap grants no new health.
                if (message.Kind == "ready" && expected is { } operation)
                {
                    if (!ReferenceEquals(worker, operation.Worker) ||
                        worker.Completion.IsCompleted || worker is not IDailyPublicationWorker held ||
                        held.OriginalIdentity != operation.WorkerIdentity)
                        throw new InvalidDataException("Original publication worker lost.");
                    if (current == operation.Prior)
                    {
                        if (!operation.Rejected || operation.Unknown)
                            return; // Only a fresh observation after the refusal can restore prior health.
                        publications!.Store.VerifyRejectedReady(current, operation.Command, operation.Candidate, operation.Before);
                        operation.ReadyAt = DateTimeOffset.UtcNow;
                        JoinExpected(operation);
                        return;
                    }
                    if (retired.Contains(current))
                        return; // Recognized late evidence grants no health or identity.
                    if (operation.Rejected)
                        throw new InvalidDataException("Candidate readiness conflicts with original rejection.");
                    if (current != operation.Identity)
                        throw new InvalidDataException("Unexpected publication readiness.");
                    publications!.Store.VerifyExpectedReady(current, operation.Command, operation.Candidate);
                    if (operation.Unknown)
                        return; // Never reconcile by unsolicited ready after an unknown result.
                    operation.ReadyAt = DateTimeOffset.UtcNow;
                    JoinExpected(operation);
                    return;
                }
                if (identity is null && (proof.SavedRevision != saved || message.ObservedNativeRevision != 1))
                    throw new InvalidDataException("Invalid first publication.");
                if (identity is not null && identity != current)
                    throw new InvalidDataException("Daily pinned identity changed.");
                if (message.Kind == "terminal" && identity is { } retained)
                    verifyTerminal(current, retained);
                else
                    verifyJournal(current);
                identity = current;
                used.Add(current.PublicationId);
                if (message.Kind == "ready")
                    lastReady = DateTimeOffset.UtcNow;
                else
                {
                    lastReady = default;
                    StopDiagnostics?.Record(DailyStopPhase.WorkerObserve, DailyStopResult.End, worker: message);
                } // A terminal proof never keeps the forwarding gate healthy.
            }
            catch (Exception error)
            {
                failed = true;
                if (expected is { } operation)
                    UnknownExpected(operation);
                StopDiagnostics?.Record(DailyStopPhase.WorkerObserve, DailyStopResult.Fail, error: error);
                throw;
            }
        }
    }
    private async Task<bool> FinishOriginalAsync(IBrokerWorker original)
    {
        await DailyStopTrace.Await(StopDiagnostics, DailyStopPhase.WorkerCompletion, () => original.Completion);
        StopDiagnostics?.Record(DailyStopPhase.WorkerConfirmedExit, original.ConfirmedNormalExit ? DailyStopResult.Yes : DailyStopResult.No);
        if (!original.ConfirmedNormalExit)
            return false;
        await DailyStopTrace.Await(StopDiagnostics, DailyStopPhase.WorkerDispose, () => original.DisposeAsync().AsTask());
        await DailyStopTrace.Await(StopDiagnostics, DailyStopPhase.DriverUnload, lifecycle.UnloadOwnedDriverAsync);
        DailyStopTrace.Call(StopDiagnostics, DailyStopPhase.ReleaseValidation, verifyReleased);
        lock (sync)
        {
            StopDiagnostics?.Record(DailyStopPhase.CompletionResult, failed ? DailyStopResult.No : DailyStopResult.Yes);
            return !failed;
        }
    }
    public async Task<bool> StopAsync()
    {
        IBrokerWorker? original;
        Task<bool> retained;
        bool started;
        lock (sync)
        {
            stop = true;
            if (expected is { } operation)
            {
                operation.Unknown = true;
                operation.Completion.TrySetResult(DailyPublishOutcome.Unknown);
            }
            lastReady = default;
            original = worker;
            retained = completion;
            started = begun;
        }
        // A freshly started broker may only have read a previously stopped configuration.
        // Re-prove absence instead of either fabricating an owned run or poisoning that store.
        if (original is null)
            return started ? await retained : await VerifyStoppedAsync();
        if (original.Completion.IsCompleted)
            return await retained;
        try
        {
            await DailyStopTrace.Await(StopDiagnostics, DailyStopPhase.StopSend, () => original.SendStopAsync(run));
        }
        catch (Exception error)
        {
            lock (sync)
                failed = true;
            StopDiagnostics?.Record(DailyStopPhase.LatchedFailure, DailyStopResult.Fail, error: error);
        }
        return await retained;
    }
    public Task<bool> RecoverAfterWorkerExitAsync()
    {
        lock (sync)
        {
            if (workerRecoveryAttempted)
                return completion;
            if (!stop || !completion.IsCompletedSuccessfully || completion.Result ||
                worker is not { ConfirmedProcessExit: true, ConfirmedNormalExit: false } original || workerRun is not { } record)
                return Task.FromResult(false);
            workerRecoveryAttempted = true;
            // Retain the one SCM cleanup task as the run completion until absence is proven.
            return completion = RecoverOriginalAsync(original, record);
        }
    }
    private async Task<bool> RecoverOriginalAsync(IBrokerWorker original, DailyPrivateRun record)
    {
        if (!await lifecycle.CleanupAfterWorkerExitAsync(record))
            return false;
        await DailyStopTrace.Await(StopDiagnostics, DailyStopPhase.WorkerDispose, () => original.DisposeAsync().AsTask());
        return true;
    }
    public DailyPublication Prepare(DailyConfiguration c, DailyRoutingState s, long r)
    {
        lock (sync)
        {
            if (publications is null ||
                !NativeGateVerified || identity is not { } original || worker is not IDailyPublicationWorker owner ||
                prepared is not null || used.Count >= 256 ||
                retired.Count >= DailyPublications.MaximumSuccessfulAppliesPerRun || s.RunId != original.RunId ||
                s.ActivePublicationId != original.PublicationId || s.NativeRevision != original.NativeRevision ||
                s.ActiveSavedRevision != original.SavedRevision || r != checked(s.SavedRevision + 1))
                throw new InvalidOperationException("Original publication unavailable.");
            verifyJournal(original);
            var held = owner.OriginalIdentity;
            if (held.ProcessId == 0 || held.CreationFileTime == 0)
                throw new InvalidDataException();
            var sid = new SecurityIdentifier(publications.Owner);
            byte[] bytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(bytes, 0);
            Guid token;
            do
            {
                token = Guid.NewGuid();
            } while (token == Guid.Empty || used.Contains(token));
            var p = new DailyPublication(
                run,
                instance,
                token,
                checked((ulong)original.NativeRevision + 1),
                r,
                c,
                bytes,
                new(held.ProcessId, held.CreationFileTime, checked((ushort)original.ListenerPort), 0),
                publications.Resolve);
            used.Add(token);
            prepared = p;
            preparedWorker = worker;
            preparedOwner = held;
            return p;
        }
    }
    public void AbandonPrepared(DailyPublication p)
    {
        lock (sync)
            if (ReferenceEquals(prepared, p))
            {
                prepared = null;
                preparedWorker = null;
                preparedOwner = null;
            }
    }
    public async Task<DailyPublishOutcome> PublishAsync(DailyPublication p, DailyRoutingState before, Func<bool> stopRequested)
    {
        if (stopRequested())
            return DailyPublishOutcome.Unknown;
        DailyExpectedPublication operation;
        IDailyPublicationWorker sender;
        lock (sync)
        {
            if (publications is null ||
                stop || failed || !ReferenceEquals(prepared, p) || !ReferenceEquals(worker, preparedWorker) ||
                worker is not IDailyPublicationWorker original || original.OriginalIdentity != preparedOwner ||
                worker.Completion.IsCompleted || identity is not { } prior || prior.RunId != before.RunId ||
                prior.PublicationId != before.ActivePublicationId || prior.NativeRevision != before.NativeRevision ||
                prior.SavedRevision != before.ActiveSavedRevision)
                throw new InvalidOperationException("Original publication dispatch refused.");
            var accepted = publications.Store.Read();
            var command = new DailyPublishCommand(
                DailyPublishCommand.CurrentSchema,
                Guid.NewGuid(),
                DailyPrepareRequest.From(p, accepted.ApplyOperationId, prior.PublicationId));
            publications.Store.VerifyPrepared(command.Candidate); // Durable acceptance precedes registration and dispatch.
            operation = new(command, p, prior, worker, original.OriginalIdentity, before);
            capture?.Register(p);
            expected = operation;
            sender = original;
            lastReady = default;
        }
        try
        {
            var reply = await sender.SendPublicationAsync(DailyStore.Bytes(operation.Command), TimeSpan.FromSeconds(2));
            DailyWorkerPublication.ValidateReply(reply, operation.Command);
            bool revoked = stopRequested();
            lock (sync)
            {
                if (revoked ||
                    stop || failed || operation.Unknown || !ReferenceEquals(worker, operation.Worker) ||
                    sender.OriginalIdentity != operation.WorkerIdentity || worker.Completion.IsCompleted)
                    UnknownExpected(operation);
                else if (reply.Outcome == "RejectedUnchanged" && operation.ReadyAt == default)
                {
                    operation.Rejected = true;
                    operation.Readback = true;
                }
                else if (reply.Outcome == "NativeReadback")
                {
                    operation.Readback = true;
                    JoinExpected(operation);
                }
                else
                    UnknownExpected(operation);
            }
            try
            {
                return await operation.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                lock (sync)
                    UnknownExpected(operation);
                return DailyPublishOutcome.Unknown;
            }
        }
        catch
        {
            lock (sync)
                UnknownExpected(operation);
            return DailyPublishOutcome.Unknown;
        }
    }
    private void UnknownExpected(DailyExpectedPublication operation)
    {
        operation.Unknown = true;
        lastReady = default;
        operation.Completion.TrySetResult(DailyPublishOutcome.Unknown);
    }
    private void JoinExpected(DailyExpectedPublication operation)
    {
        if (operation.Unknown || stop || failed || !operation.Readback || operation.ReadyAt == default)
            return;
        if (DateTimeOffset.UtcNow - operation.ReadyAt >= TimeSpan.FromSeconds(5))
        {
            UnknownExpected(operation);
            return;
        }
        if (!operation.Joined)
        {
            if (!operation.Rejected)
                retired.Add(operation.Prior);
            identity = operation.Rejected ? operation.Prior : operation.Identity;
            prepared = null;
            operation.Joined = true;
        }
        lastReady = operation.ReadyAt;
        operation.Completion.TrySetResult(operation.Rejected ? DailyPublishOutcome.Rejected : DailyPublishOutcome.Observed);
    }
}
