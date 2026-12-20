using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal enum DailyPublishOutcome
{
    Observed, Rejected, Unknown
}
internal interface IDailyRuntime
{
    bool NativeGateVerified
    {
        get;
    }
    bool IsNativeLinked => false;
    bool FormalApplyVerified => false;
    DailyPublication Prepare(DailyConfiguration configuration, DailyRoutingState before, long savedRevision);
    Task<DailyPublishOutcome> PublishAsync(DailyPublication publication, DailyRoutingState before, Func<bool> stopRequested);
    Task<bool> StopAsync();
    void AbandonPrepared(DailyPublication publication)
    {
    }
}
internal sealed class DailyUnavailableRuntime : IDailyRuntime
{
    public bool NativeGateVerified => false;
    public DailyPublication Prepare(DailyConfiguration c, DailyRoutingState b, long s) => throw new InvalidOperationException("Daily native worker not linked.");
    public Task<DailyPublishOutcome> PublishAsync(DailyPublication p, DailyRoutingState b, Func<bool> stop) => Task.FromResult(DailyPublishOutcome.Unknown);
    public Task<bool> StopAsync() => Task.FromResult(false);
}
internal sealed class DailyPublicationRuntime : IDailyRuntime, IDisposable
{
    private readonly DailyPublications maps;
    private readonly DailyDriverSession session;
    private readonly byte[] sid;
    private readonly DriverRelayBinding? relay;
    private readonly Func<string, DriverApplicationId> resolve;
    private readonly Func<bool> gate;
    private Guid journalToken;
    internal DailyPublicationRuntime(
        DailyPublications maps,
        IExperimentalDriverTransport transport,
        DailyStore store,
        string owner,
        DriverRelayBinding? relay,
        Func<string, DriverApplicationId> resolve,
        Func<bool> gate)
    {
        this.maps = maps;
        this.relay = relay;
        this.resolve = resolve;
        this.gate = gate;
        var identity = new SecurityIdentifier(owner);
        sid = new byte[identity.BinaryLength];
        identity.GetBinaryForm(sid, 0);
        session = new(transport, (r, b) => store.Journal(journalToken, r, b));
    }
    public bool NativeGateVerified => false; // Publication fixture alone has no original worker/listener proof.
    public bool IsNativeLinked => false;
    public void AbandonPrepared(DailyPublication publication) => maps.Rejected(publication);
    public DailyPublication Prepare(DailyConfiguration c, DailyRoutingState b, long saved) => maps.Prepare(c, sid, relay, saved, checked((ulong)b.NativeRevision! + 1), resolve);
    public Task<DailyPublishOutcome> PublishAsync(DailyPublication candidate, DailyRoutingState before, Func<bool> stopRequested) => Task.Run(() =>
    {
        journalToken = candidate.Token;
        try
        {
            if (!gate())
                return DailyPublishOutcome.Unknown;
            session.Publish(candidate, checked((ulong)before.NativeRevision!.Value), before.ActivePublicationId!.Value, () =>
            {
                if (stopRequested())
                    throw new OperationCanceledException();
                if (!gate())
                    throw new IOException("Original native listener gate unavailable.");
            });
            maps.Published(candidate);
            return DailyPublishOutcome.Observed;
        }
        catch (DriverOperationException)
        {
            if (session.ProveUnchanged(checked((ulong)before.NativeRevision!.Value), before.ActivePublicationId!.Value))
            {
                maps.Rejected(candidate);
                return DailyPublishOutcome.Rejected;
            }
            return DailyPublishOutcome.Unknown;
        }
        catch
        {
            return DailyPublishOutcome.Unknown;
        }
    });
    // This isolated publication fixture cannot attest to real host/process/socket cleanup.
    public Task<bool> StopAsync() => Task.FromResult(false);
    public void Dispose() => session.Dispose();
}

internal sealed class DailyBroker
{
    private readonly string owner;
    private readonly DailyStore store;
    private readonly IDailyRuntime runtime;
    private readonly object sync = new();
    private DailyRoutingState state;
    private Task work = Task.CompletedTask;
    private bool stopRequested, stopping;
    private readonly DailyUpstreamProbe probe;
    private readonly DailyRecentConnections recent;
    private readonly Dictionary<Guid, (string Fingerprint, Task<ExperimentalResponse> Result)> probes = new();
    private const string OpenCleanup = "daily_start_cleanup_pending";
    private readonly Action? verifyPreviousExit;
    private bool previousRun;
    internal DailyBroker(
        string owner,
        DailyStore store,
        IDailyRuntime? runtime = null,
        bool attachedToOriginalRun = false,
        DailyUpstreamProbe? probe = null,
        DailyRecentConnections? recent = null,
        Action? verifyPreviousExit = null)
    {
        this.recent = recent ?? new();
        this.probe = probe ?? new();
        this.owner = owner;
        this.store = store;
        this.runtime = runtime ?? new DailyUnavailableRuntime();
        state = store.Read();
        this.verifyPreviousExit = verifyPreviousExit;
        if (!attachedToOriginalRun && state.RunId is not null && state.State != ExperimentalRunState.Stopped)
        {
            var before = state;
            previousRun = runtime is DailyAttributedRuntime;
            if (previousRun && PendingFirstOpen(state) is { } reason)
            {
                if (PreviousProcessEnded(requireInitialPreparation: true))
                {
                    state = ConfirmedStopped(state, reason);
                    previousRun = false;
                }
                else
                    state = Unconfirmed(state, state.ReasonCode!); // Preserve the reason for a later explicit check.
            }
            else
                state = Unconfirmed(state, "daily_restart_requires_reconcile");
            store.WriteRestartState(before, state);
        }
    }
    // Only the typed failure of the very first driver open can produce this
    // marker. There was no capture handle or published filter. Never infer that
    // from an empty new runtime, a Win32 error number, or an ordinary Stop.
    private static string? PendingFirstOpen(DailyRoutingState value)
    {
        if (value.State is not (ExperimentalRunState.Stopping or ExperimentalRunState.Unknown) ||
            value.ActiveConfiguration is not null || value.ApplyPhase != DailyApplyPhase.None ||
            value.RunId is null || value.ReasonCode is not { } marker)
            return null;
        if (marker == OpenCleanup)
            return "daily_driver_open_failed"; // Older v3 receipts omitted the error.
        const string prefix = OpenCleanup + "_";
        if (!marker.StartsWith(prefix, StringComparison.Ordinal) ||
            !uint.TryParse(marker.AsSpan(prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint error) ||
            marker != prefix + error.ToString(System.Globalization.CultureInfo.InvariantCulture))
            return null;
        return "daily_driver_open_failed_" + marker[prefix.Length..];
    }
    // This adapter owns the listener, WinDivert handles and dynamic WFP session
    // in the broker process. An unused replacement runtime is not proof that
    // the previous process exited. Never use this for the separate worker adapter.
    private bool PreviousProcessEnded(bool requireInitialPreparation)
    {
        if (verifyPreviousExit is null || runtime is not DailyAttributedRuntime attributed || !attributed.Fresh)
            return false;
        try
        {
            if (requireInitialPreparation && !store.HasOnlyInitialPreparation(state))
                return false;
            verifyPreviousExit();
            return true;
        }
        catch
        {
            return false;
        }
    }
    internal static DailyBroker OpenProtected(BrokerInstallation install)
    {
        var current = BrokerInstallation.LoadCurrent(readOnlyExistingRuntime: true);
        if (current.OwnerSid != install.OwnerSid ||
            current.Root != install.Root || current.ManifestSha256 != install.ManifestSha256 ||
            current.InstallMarkerSha256 != install.InstallMarkerSha256)
            throw new UnauthorizedAccessException();
        string path = Path.Combine(current.DataDirectory, "experiment.db");
        BrokerInstallation.AssertProtected(path, false, false);
        return new(current.OwnerSid, new(path, current.OwnerSid));
    }
    internal Task Pending
    {
        get
        {
            lock (sync)
                return work;
        }
    }
    private DailyStopTrace? StopDiagnostic => (runtime as IDailyRunRuntime)?.StopDiagnostics;
    private void PersistStopState() => DailyStopTrace.Call(
        StopDiagnostic,
        state.State == ExperimentalRunState.Stopped ? DailyStopPhase.StoppedPersist : DailyStopPhase.UnknownPersist,
        () => store.WriteState(state));
    internal async Task InitializeAsync()
    {
        if (runtime is not IDailyRunRuntime linked)
            return;
        bool verified = await linked.VerifyStoppedAsync();
        lock (sync)
        {
            if (!verified)
            {
                state = Unconfirmed(state, "daily_existing_objects_unknown");
                store.WriteState(state);
            }
            else if (state.State == ExperimentalRunState.Stopped && (state.ApplyPhase != DailyApplyPhase.None || state.ApplyOperationId is not null))
            {
                state = ConfirmedStopped(state, state.ReasonCode ?? "daily_stopped");
                PersistStopState();
            }
        }
    }
    internal ExperimentalResponse Handle(byte[] bytes, string caller) => HandleAsync(bytes, caller).GetAwaiter().GetResult();
    internal async Task<ExperimentalResponse> HandleAsync(byte[] bytes, string caller)
    {
        Guid id = Guid.Empty;
        try
        {
            var request = DailyStore.Parse<ExperimentalRequest>(bytes);
            id = request.RequestId;
            if (caller != owner)
                return Error(id, "unauthorized");
            if (request.Version != new ExperimentalVersion(3, 0))
                return Error(id, "unsupported_version");
            // A one-shot owner-only operation. Do not fingerprint or journal the plaintext request.
            if (request.Operation == DailyRoutingProtocol.ProtectLogin)
            {
                try
                {
                    if (id == Guid.Empty || request.Payload.ValueKind != JsonValueKind.Object)
                        return Error(id, "invalid_request");
                    var login = request.Payload.Deserialize<DailyProtectLoginPayload>(DailyStore.Json);
                    if (login is null || !DailyRoutingValidation.ValidLogin(login))
                        return Error(id, "invalid_request");
                    return Ok(id, DailyLogin.Seal(login));
                }
                catch (JsonException)
                {
                    return Error(id, "invalid_request");
                }
                catch (Exception)
                {
                    return Error(id, "credential_unavailable");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
            }
            if (id == Guid.Empty ||
                request.Operation is not ("get_state" or "save" or "apply" or "start" or "stop" or "test_upstream" or "get_connections" or "clear_connections"))
                return Error(id, "invalid_request");
            if (request.Operation is DailyRoutingProtocol.GetConnections or DailyRoutingProtocol.ClearConnections)
                return Connections(request);
            if (request.Operation == DailyRoutingProtocol.TestUpstream)
            {
                if (request.Payload.ValueKind != System.Text.Json.JsonValueKind.Object)
                    return Error(id, "invalid_request");
                return await TestUpstreamAsync(request);
            }
            lock (sync)
            {
                if (request.Operation == DailyRoutingProtocol.GetState)
                {
                    if (request.Payload.ValueKind != System.Text.Json.JsonValueKind.Object || request.Payload.EnumerateObject().Any())
                        return Error(id, "invalid_request");
                    var exposed = state;
                    if (runtime is IDailyRunRuntime && state.State == ExperimentalRunState.Running && !runtime.NativeGateVerified)
                    {
                        state = Unconfirmed(state, "daily_runtime_identity_lost");
                        store.WriteState(state);
                        exposed = state;
                        var prior = work;
                        work = Task.Run(async () =>
                        {
                            try
                            {
                                await runtime.StopAsync();
                                await prior;
                            }
                            catch { }
                        });
                    }
                    if (!runtime.NativeGateVerified && (state.State == ExperimentalRunState.Running || state.ApplyPhase == DailyApplyPhase.Confirmed))
                        exposed = Unconfirmed(state, "daily_native_not_linked") with
                        {
                            State = ExperimentalRunState.Unavailable
                        };
                    DailyStore.ValidateState(exposed);
                    return Ok(id, exposed);
                }
                string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Operation + "\n" + request.Payload.GetRawText())));
                if (probes.ContainsKey(id))
                    throw new ExperimentalBrokerException("request_id_conflict");
                var replay = store.Lookup(id, fingerprint);
                if (replay is not null)
                    return replay;
                var before = state;
                DailyPublication? candidate = null;
                try
                {
                    if (request.Operation == DailyRoutingProtocol.Save)
                    {
                        var save = DailyStore.Parse<DailySavePayload>(Encoding.UTF8.GetBytes(request.Payload.GetRawText()));
                        Validate(save.Configuration);
                        if (state.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped) || !work.IsCompleted)
                            throw new ExperimentalBrokerException("run_conflict");
                        if (save.ExpectedSavedRevision != state.SavedRevision)
                            throw new ExperimentalBrokerException("revision_conflict");
                        // Saving a configuration does not establish that a failed driver open recovered.
                        const string openFailure = "daily_driver_open_failed_";
                        bool keepFailure = state.State == ExperimentalRunState.Stopped && state.ReasonCode is { } reason &&
                            reason.StartsWith(openFailure, StringComparison.Ordinal) && reason.Length <= openFailure.Length + 10 &&
                            uint.TryParse(
                                reason.AsSpan(openFailure.Length),
                                System.Globalization.NumberStyles.None,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out _);
                        var next = state with
                        {
                            SavedRevision = checked(state.SavedRevision + 1),
                            SavedConfiguration = save.Configuration,
                            ReasonCode = keepFailure || state.ReasonCode == "daily_driver_open_failed" ? state.ReasonCode : "daily_saved"
                        };
                        var response = Ok(id, new ExperimentalSaveResult(next.SavedRevision));
                        store.Commit(id, fingerprint, response, next, previous: before);
                        state = next;
                        return response;
                    }
                    if (request.Operation == DailyRoutingProtocol.Apply)
                    {
                        var apply = DailyStore.Parse<DailyApplyPayload>(Encoding.UTF8.GetBytes(request.Payload.GetRawText()));
                        if (DailyRoutingValidation.Validate(apply).Count != 0)
                            throw new ExperimentalBrokerException("invalid_request");
                        Validate(apply.Configuration);
                        if (state.State != ExperimentalRunState.Running ||
                            state.ApplyPhase == DailyApplyPhase.Applying || !work.IsCompleted || state.RunId != apply.RunId)
                            throw new ExperimentalBrokerException("run_conflict");
                        if (runtime.IsNativeLinked && !runtime.FormalApplyVerified)
                            throw new ExperimentalBrokerException("online_apply_unvalidated");
                        if (state.SavedRevision != apply.ExpectedSavedRevision ||
                            state.ActiveSavedRevision != apply.ExpectedActiveSavedRevision ||
                            state.ActivePublicationId != apply.ExpectedPublicationId)
                            throw new ExperimentalBrokerException("revision_conflict");
                        candidate = runtime.Prepare(apply.Configuration, state, checked(state.SavedRevision + 1));
                        if (candidate.RunId != state.RunId ||
                            candidate.SavedRevision != state.SavedRevision + 1 ||
                            candidate.NativeRevision != checked((ulong)state.NativeRevision!.Value + 1))
                            throw new InvalidDataException("Prepared candidate identity mismatch.");
                        var accepted = new DailyApplyAccepted(Guid.NewGuid(), apply.RunId, candidate.SavedRevision);
                        var next = Unconfirmed(state, "daily_apply_pending") with
                        {
                            SavedRevision = candidate.SavedRevision,
                            SavedConfiguration = candidate.Configuration,
                            ApplyPhase = DailyApplyPhase.Applying,
                            ApplyOperationId = accepted.OperationId
                        };
                        var response = Ok(id, accepted);
                        store.Commit(id, fingerprint, response, next, candidate, before);
                        state = next;
                        stopRequested = false;
                        work = Task.Run(() => PublishAsync(candidate, before, accepted.OperationId));
                        return response;
                    }
                    if (request.Operation == DailyRoutingProtocol.Stop)
                    {
                        var stop = DailyStore.Parse<ExperimentalStopPayload>(Encoding.UTF8.GetBytes(request.Payload.GetRawText()));
                        if (stop.RunId == Guid.Empty)
                            throw new ExperimentalBrokerException("invalid_request");
                        if (stop.RunId != state.RunId)
                            throw new ExperimentalBrokerException("run_conflict");
                        if (state.RunId is null)
                            throw new ExperimentalBrokerException("unavailable");
                        if (previousRun)
                        {
                            // Only a new, explicit stop for this exact run may reconcile
                            // an interrupted run without a first-open failure marker.
                            var failure = PendingFirstOpen(state);
                            if (!PreviousProcessEnded(requireInitialPreparation: failure is not null))
                                throw new ExperimentalBrokerException("outcome_unknown");
                            var recovered = ConfirmedStopped(state, failure ?? "daily_stopped");
                            var accepted = Ok(id, new ExperimentalAccepted(state.RunId.Value));
                            store.Commit(id, fingerprint, accepted, recovered, previous: before);
                            state = recovered;
                            previousRun = false;
                            return accepted;
                        }
                        var next = Unconfirmed(state, "daily_stop_requested");
                        if (runtime is DailyAttributedRuntime && state.State == ExperimentalRunState.Starting)
                            next = next with
                            {
                                State = ExperimentalRunState.Stopping
                            };
                        var response = Ok(id, new ExperimentalAccepted(state.RunId.Value));
                        DailyStopTrace.Call(StopDiagnostic, DailyStopPhase.StopAcceptedPersist, () => store.Commit(id, fingerprint, response, next, previous: before));
                        state = next;
                        stopRequested = true;
                        if (!stopping)
                        {
                            stopping = true;
                            var prior = work;
                            Task<bool>? revoke = runtime is IDailyRunRuntime ? runtime.StopAsync() : null;
                            work = Task.Run(() => StopAsync(prior, revoke));
                        }
                        return response;
                    }
                    var start = DailyStore.Parse<ExperimentalStartPayload>(Encoding.UTF8.GetBytes(request.Payload.GetRawText()));
                    if (!ExperimentalProtocol.IsValidDurationSeconds(start.DurationSeconds))
                        throw new ExperimentalBrokerException("invalid_request");
                    if (start.ExpectedSavedRevision != state.SavedRevision)
                        throw new ExperimentalBrokerException("revision_conflict");
                    if (state.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped) || !work.IsCompleted)
                        throw new ExperimentalBrokerException("run_conflict");
                    if (runtime is not IDailyRunRuntime running || state.SavedConfiguration is null || state.SavedRevision < 1)
                        throw new ExperimentalBrokerException("unavailable");
                    if (!state.SavedConfiguration.Rules.Any(r => r.Enabled))
                        throw new ExperimentalBrokerException("empty_policy_unsupported");
                    ValidateLogins(state.SavedConfiguration);
                    if (runtime is DailyAttributedRuntime attributed && !attributed.CheckOwnership())
                        throw new ExperimentalBrokerException("owner_check_failed");
                    var run = Guid.NewGuid();
                    var starting = state with
                    {
                        State = ExperimentalRunState.Starting,
                        RunId = run,
                        ApplyPhase = DailyApplyPhase.None,
                        ApplyOperationId = null,
                        ReasonCode = "daily_start_pending"
                    };
                    Func<Task<DailyRuntimeIdentity>> begin = running is DailyAttributedRuntime current ?
                        current.PrepareStart(run, starting.SavedRevision, starting.SavedConfiguration!, start.DurationSeconds) :
                        () => running.StartAsync(run, starting.SavedRevision, starting.SavedConfiguration!, start.DurationSeconds);
                    var receipt = Ok(id, new ExperimentalAccepted(run));
                    store.Commit(id, fingerprint, receipt, starting, previous: before);
                    state = starting;
                    stopRequested = false;
                    previousRun = false;
                    work = Task.Run(() => StartAsync(running, starting, begin));
                    return receipt;
                }
                catch (Exception error) when (error is ExperimentalBrokerException or System.Text.Json.JsonException or InvalidDataException or ArgumentException or InvalidOperationException)
                {
                    if (candidate is not null)
                        runtime.AbandonPrepared(candidate);
                    string code = error is ExperimentalBrokerException e ? e.Code : "invalid_request";
                    var response = Error(id, code);
                    store.Commit(id, fingerprint, response, before, previous: before);
                    return response; // Persistent rejection, no configuration/native mutation.
                }
            }
        }
        catch (ExperimentalBrokerException e)
        {
            return Error(id, e.Code);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or InvalidDataException)
        {
            return Error(id, "invalid_request");
        }
        catch
        {
            lock (sync)
            {
                state = Unconfirmed(state, "daily_storage_or_dispatch_unknown");
                try
                {
                    store.WriteState(state);
                }
                catch { }
            }
            return Error(id, "outcome_unknown");
        }
    }
    private ExperimentalResponse Connections(ExperimentalRequest request)
    {
        lock (sync)
        {
            string? fingerprint = null;
            ExperimentalResponse Record(ExperimentalResponse response)
            {
                var latest = store.Read();
                store.Commit(request.RequestId, fingerprint!, response, latest, previous: latest);
                return response;
            }
            try
            {
                bool clear = request.Operation == DailyRoutingProtocol.ClearConnections;
                if (clear)
                {
                    if (request.Payload.ValueKind != System.Text.Json.JsonValueKind.Object)
                        return Error(request.RequestId, "invalid_request");
                    fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Operation + "\n" + request.Payload.GetRawText())));
                    if (probes.ContainsKey(request.RequestId))
                        return Error(request.RequestId, "request_id_conflict");
                    var replay = store.Lookup(request.RequestId, fingerprint);
                    if (replay is not null)
                        return replay;
                }
                if (DailyRoutingValidation.ValidateRequest(request).Count != 0)
                    return clear ? Record(Error(request.RequestId, "invalid_request")) : Error(request.RequestId, "invalid_request");
                byte[] payload = Encoding.UTF8.GetBytes(request.Payload.GetRawText());
                if (!clear)
                    return Ok(request.RequestId, recent.Read(DailyStore.Parse<DailyGetConnectionsPayload>(payload)));
                try
                {
                    return Record(Ok(request.RequestId, recent.Clear(DailyStore.Parse<DailyClearConnectionsPayload>(payload))));
                }
                catch (ExperimentalBrokerException e)
                {
                    return Record(Error(request.RequestId, e.Code));
                }
            }
            catch (ExperimentalBrokerException e)
            {
                return Error(request.RequestId, e.Code);
            }
            catch
            {
                return Error(request.RequestId, "outcome_unknown");
            } // Never change engine state for collection failures.
        }
    }
    private async Task<ExperimentalResponse> TestUpstreamAsync(ExperimentalRequest request)
    {
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Operation + "\n" + request.Payload.GetRawText())));
        Task<ExperimentalResponse>? original = null;
        TaskCompletionSource<ExperimentalResponse>? own = null;
        DailyUpstream? snapshot = null;
        long revision = 0;
        ExperimentalResponse Record(ExperimentalResponse response)
        {
            var latest = store.Read();
            store.Commit(request.RequestId, fingerprint, response, latest, previous: latest);
            return response;
        }
        try
        {
            lock (sync)
            {
                var replay = store.Lookup(request.RequestId, fingerprint);
                if (replay is not null)
                    return replay;
                if (probes.TryGetValue(request.RequestId, out var pending))
                {
                    if (pending.Fingerprint != fingerprint)
                        return Error(request.RequestId, "request_id_conflict");
                    original = pending.Result;
                }
                else
                {
                    try
                    {
                        var payload = DailyStore.Parse<DailyTestUpstreamPayload>(Encoding.UTF8.GetBytes(request.Payload.GetRawText()));
                        if (payload.UpstreamId == Guid.Empty || payload.ExpectedSavedRevision < 1)
                            throw new ExperimentalBrokerException("invalid_request");
                        var saved = store.Read();
                        if (saved.SavedRevision != payload.ExpectedSavedRevision)
                            throw new ExperimentalBrokerException("revision_conflict");
                        snapshot = saved.SavedConfiguration?.Upstreams.SingleOrDefault(p => p.Id == payload.UpstreamId);
                        if (snapshot is null)
                            throw new ExperimentalBrokerException("upstream_not_found");
                        snapshot = snapshot with
                        {
                        };
                        if (probes.Count >= 2)
                            throw new ExperimentalBrokerException("busy");
                        revision = saved.SavedRevision;
                        own = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        probes.Add(request.RequestId, (fingerprint, own.Task));
                    }
                    catch (Exception e) when (e is ExperimentalBrokerException or System.Text.Json.JsonException or ArgumentException or InvalidDataException)
                    {
                        return Record(Error(request.RequestId, e is ExperimentalBrokerException rejected ? rejected.Code : "invalid_request"));
                    }
                }
            }
            if (original is not null)
                return await original;
            var result = await probe.TestAsync(snapshot!, revision);
            lock (sync)
            {
                var response = Record(Ok(request.RequestId, result));
                own!.TrySetResult(response);
                probes.Remove(request.RequestId);
                return response;
            }
        }
        catch (ExperimentalBrokerException e) when (own is null)
        {
            return Error(request.RequestId, e.Code);
        }
        catch
        {
            // Probe or request-ledger failure never mutates engine/configuration state.
            var response = Error(request.RequestId, "outcome_unknown");
            lock (sync)
            {
                own?.TrySetResult(response);
                if (own is not null)
                    probes.Remove(request.RequestId);
            }
            return response;
        }
    }
    private async Task StartAsync(IDailyRunRuntime running, DailyRoutingState starting, Func<Task<DailyRuntimeIdentity>> begin)
    {
        try
        {
            Task<DailyRuntimeIdentity> original;
            lock (sync)
            {
                if (stopRequested)
                    throw new IOException("Start revoked before dispatch.");
                original = begin();
            }
            var proof = await original;
            lock (sync)
            {
                if (stopRequested ||
                    proof.RunId != starting.RunId || proof.SavedRevision != starting.SavedRevision ||
                    proof.InstanceId == Guid.Empty || proof.PublicationId == Guid.Empty || proof.NativeRevision != 1 ||
                    proof.ListenerPort is < 1 or > 65535 || !running.NativeGateVerified)
                    throw new IOException("Original daily start not confirmed.");
                state = state with
                {
                    State = ExperimentalRunState.Running,
                    ActiveSavedRevision = proof.SavedRevision,
                    ActiveConfiguration = starting.SavedConfiguration,
                    ActivePublicationId = proof.PublicationId,
                    NativeRevision = proof.NativeRevision,
                    ReasonCode = "daily_runtime_readback"
                };
                store.WriteState(state);
            }
        }
        catch (DailyDriverOpenException error) when (running is DailyAttributedRuntime attributed && attributed.DriverOpenFailedBeforePublication)
        {
            lock (sync)
            {
                state = Unconfirmed(state, OpenCleanup + "_" + unchecked((uint)error.NativeErrorCode).ToString(System.Globalization.CultureInfo.InvariantCulture)) with
                {
                    State = ExperimentalRunState.Stopping
                };
                try
                {
                    store.WriteState(state);
                }
                catch
                {
                    state = Unconfirmed(state, "daily_state_persistence_unknown");
                }
            }
        }
        catch
        {
            lock (sync)
            {
                state = Unconfirmed(state, "daily_start_unknown");
                try
                {
                    store.WriteState(state);
                }
                catch { }
            }
        }
        _ = ObserveCompletionAsync(running, starting.RunId!.Value);
    }
    private async Task ObserveCompletionAsync(IDailyRunRuntime running, Guid run)
    {
        bool confirmed = false;
        try
        {
            confirmed = await running.Completion;
        }
        catch { }
        lock (sync)
        {
            if (state.RunId != run || stopping || state.State == ExperimentalRunState.Stopped)
                return;
            state = confirmed ? ConfirmedStopped(state, running.CompletionReason ?? "daily_stopped") : Unconfirmed(state, running.CompletionReason ?? "daily_worker_exit_unconfirmed");
            try
            {
                PersistStopState();
            }
            catch
            {
                state = Unconfirmed(state, "daily_state_persistence_unknown");
            }
        }
    }
    private async Task StopAsync(Task prior, Task<bool>? revoke)
    {
        bool verified = false;
        try
        {
            await prior;
            if (revoke is not null)
                await revoke;
            verified = await runtime.StopAsync();
            if (!verified && runtime is IDailyRunRuntime linked)
                verified = await linked.RecoverAfterWorkerExitAsync();
        }
        catch { }
        lock (sync)
        {
            state = verified && runtime.IsNativeLinked ? ConfirmedStopped(state, (runtime as DailyAttributedRuntime)?.CompletionReason ?? "daily_stopped") : Unconfirmed(state, "daily_stop_unverified");
            try
            {
                PersistStopState();
            }
            catch
            {
                state = Unconfirmed(state, "daily_state_persistence_unknown");
            }
            stopping = false;
        }
    }
    internal async Task ShutdownAsync()
    {
        Task original;
        lock (sync)
        {
            stopRequested = true;
            original = work;
        }
        // Revoke immediately; then retain every original startup/control/cleanup operation.
        Task<bool> stopping = runtime.StopAsync();
        await original;
        bool confirmed = false;
        try
        {
            confirmed = await stopping;
        }
        catch { }
        if (runtime is IDailyRunRuntime run)
            try
            {
                confirmed = await run.StopAsync();
            }
            catch
            {
                confirmed = false;
            }
        lock (sync)
        {
            if (previousRun || state.RunId is null || state.State == ExperimentalRunState.Stopped)
                return;
            state = confirmed ? ConfirmedStopped(state, (runtime as DailyAttributedRuntime)?.CompletionReason ?? "daily_stopped") : Unconfirmed(state, "daily_shutdown_unverified");
            PersistStopState();
        }
    }
    private async Task PublishAsync(DailyPublication publication, DailyRoutingState before, Guid operation)
    {
        DailyPublishOutcome outcome;
        try
        {
            outcome = await runtime.PublishAsync(publication, before, () =>
            {
                lock (sync)
                    return stopRequested;
            });
        }
        catch
        {
            outcome = DailyPublishOutcome.Unknown;
        }
        lock (sync)
        {
            try
            {
                state = store.CompleteApply(operation, publication, before, outcome, runtime.NativeGateVerified, stopRequested, runtime as IDailyAttributedRuntime);
            }
            catch
            {
                // Never overwrite a newer saved draft, Stop, or another operation with stale work.
                try
                {
                    state = Unconfirmed(store.Read(), "daily_state_persistence_unknown");
                }
                catch
                {
                    state = Unconfirmed(state, "daily_state_persistence_unknown");
                }
            }
            // Observation failures cannot affect the authoritative publish verdict.
            try
            {
                recent.Applied(before, state);
            }
            catch
            {
                recent.Unavailable();
            }
        }
    }
    private static void Validate(DailyConfiguration configuration)
    {
        if (DailyRoutingValidation.Validate(configuration).Count != 0)
            throw new InvalidDataException();
        foreach (var r in configuration.Rules)
            BrokerInstallation.ValidateLocalPath(r.Executable);
        ValidateLogins(configuration);
    }
    private static void ValidateLogins(DailyConfiguration configuration)
    {
        try
        {
            foreach (var upstream in configuration.Upstreams)
                if (upstream.ProtectedLogin is not null)
                    _ = DailyLogin.Open(upstream);
        }
        catch (Exception)
        {
            throw new ExperimentalBrokerException("credential_unavailable");
        }
    }
    private static DailyRoutingState Unconfirmed(DailyRoutingState state, string reason) => state with
    {
        State = ExperimentalRunState.Unknown,
        ActiveConfiguration = null,
        ActiveSavedRevision = null,
        ActivePublicationId = null,
        NativeRevision = null,
        ApplyPhase = state.ApplyOperationId is null ? DailyApplyPhase.None : DailyApplyPhase.Unknown,
        ReasonCode = reason
    };
    private static DailyRoutingState ConfirmedStopped(DailyRoutingState state, string reason) => Unconfirmed(state, reason) with { State = ExperimentalRunState.Stopped, ApplyPhase = DailyApplyPhase.None, ApplyOperationId = null };
    private static ExperimentalResponse Ok(Guid id, object value) => new()
    {
        Version = new(3, 0),
        RequestId = id,
        Success = true,
        Payload = System.Text.Json.JsonSerializer.SerializeToElement(value, DailyStore.Json)
    };
    private static ExperimentalResponse Error(Guid id, string code) => new()
    {
        Version = new(3, 0),
        RequestId = id,
        Success = false,
        Error = new(code, "Winflux daily operation refused or not linked; read state.", false)
    };
}

internal sealed class DailyBrokerPipe(DailyBroker broker, string owner)
{
    internal string PipeName => DailyRoutingProtocol.PipePrefix + owner;
    internal async Task RunAsync(CancellationToken stop, Action? listening = null)
    {
        while (!stop.IsCancellationRequested)
        {
            using var pipe = LocalPipeHost.CreateRestrictedPipe(PipeName, owner);
            listening?.Invoke();
            listening = null;
            await pipe.WaitForConnectionAsync(stop);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                byte[] frame = await WireProtocol.ReadFrameAsync(pipe, deadline.Token);
                string? sid = null;
                pipe.RunAsClient(() =>
                {
                    using var identity = WindowsIdentity.GetCurrent(true);
                    sid = identity?.User?.Value;
                });
                await BrokerPrivateFrames.WriteAsync(pipe, await broker.HandleAsync(frame, sid ?? "")).WaitAsync(deadline.Token);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException) { }
        }
    }
}
