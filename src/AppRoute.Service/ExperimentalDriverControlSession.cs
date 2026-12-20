using System.Security.Cryptography;

namespace AppRoute.Service;

public sealed record PendingDriverMutation(DriverCommand Command, ulong RequestId, ulong ExpectedRevision, ulong Revision, string RequestSha256);
public enum DriverReconciliationKind
{
    RequestedStateObserved, PriorRevisionObserved, Unresolved
}
public sealed record DriverReconciliation(DriverReconciliationKind Kind, PendingDriverMutation Mutation, ExperimentalDriverReply Observation);
public sealed class DriverOutcomeUnknownException(Exception cause) : IOException(
    "Driver mutation outcome is unknown. Query reconciliation is required; mutation replay is prohibited in this session.",
    cause);

// Low-level, serialized control only. No Profile adapter, listener, relay authorization or production status mapping.
// The transport is owned by this session and MUST NOT also be called by another controller.
public sealed class ExperimentalDriverControlSession(IExperimentalDriverTransport transport) : IDisposable
{
    internal Func<DriverRequest, byte[]> EncodeRequest { get; init; } = ExperimentalDriverWire.Encode;
    internal Func<byte[], DriverRequest, ExperimentalDriverReply> DecodeResponse { get; init; } = (bytes, request) => ExperimentalDriverWire.Decode(bytes, request);
    internal int ReplyByteCount { get; init; } = ExperimentalDriverWire.ReplyBytes;
    internal Action<DriverRequest, byte[]>? BeforeMutation
    {
        get; init;
    }
    // Daily 1.2 may Abort its originally acknowledged stage after a definite Activate rejection.
    internal bool PreserveConfirmedStageOnFailure
    {
        get; init;
    }
    private readonly object sync = new();
    private ulong nextId;
    private ulong? confirmedStage;
    private bool disposed;
    private ExperimentalDriverReply? observation;
    private PendingDriverMutation? pending;
    public ExperimentalDriverReply? LastObservation
    {
        get
        {
            lock (sync)
                return observation;
        }
    }
    public PendingDriverMutation? UncertainMutation
    {
        get
        {
            lock (sync)
                return pending;
        }
    }
    // No dual-stack host/readiness proof or durable restart reconciliation exists in this slice.
    public bool ForwardingPermitted => false;

    public ExperimentalDriverReply Query()
    {
        lock (sync)
        {
            CheckOpen();
            return QueryCore();
        }
    }
    private ExperimentalDriverReply QueryCore()
    {
        try
        {
            var request = new DriverRequest(DriverCommand.Query, NewId());
            var reply = Exchange(request, EncodeRequest(request));
            ExperimentalDriverWire.ValidateAcknowledgment(reply, request);
            observation = reply;
            if (confirmedStage != reply.StagedRevision)
                confirmedStage = null;
            return reply;
        }
        catch
        {
            observation = null;
            confirmedStage = null;
            throw;
        }
    }

    public ExperimentalDriverReply Stage(ExperimentalDriverPolicy policy, ulong expectedRevision, ulong newRevision)
        => StagePublication(policy, expectedRevision, newRevision, Guid.Empty);
    internal ExperimentalDriverReply StagePublication(ExperimentalDriverPolicy policy, ulong expectedRevision, ulong newRevision, Guid token)
    {
        lock (sync)
        {
            Ready(expectedRevision);
            if (observation!.StagedRevision != 0)
                throw new InvalidOperationException("An existing staged candidate must be reconciled first.");
            return Mutate(new(DriverCommand.Stage, NewId(), expectedRevision, newRevision, policy, token));
        }
    }
    public ExperimentalDriverReply Activate(ulong expectedRevision, ulong stagedRevision)
    {
        lock (sync)
        {
            Ready(expectedRevision);
            RequireKnownStage(stagedRevision);
            return Mutate(new(DriverCommand.Activate, NewId(), expectedRevision, stagedRevision));
        }
    }
    public ExperimentalDriverReply Abort(ulong expectedRevision, ulong stagedRevision)
    {
        lock (sync)
        {
            Ready(expectedRevision);
            RequireKnownStage(stagedRevision);
            return Mutate(new(DriverCommand.Abort, NewId(), expectedRevision, stagedRevision));
        }
    }
    public ExperimentalDriverReply Stop(ulong expectedRevision)
    {
        lock (sync)
        {
            Ready(expectedRevision);
            return Mutate(new(DriverCommand.Stop, NewId(), expectedRevision, expectedRevision));
        }
    }

    private ExperimentalDriverReply Mutate(DriverRequest request)
    {
        // Encode before recording/dispatch: local validation failures are definite no-ops.
        byte[] bytes = EncodeRequest(request);
        BeforeMutation?.Invoke(request, bytes.ToArray()); // Durable owner intent before any native dispatch.
        var intent = new PendingDriverMutation(
            request.Command,
            request.RequestId,
            request.ExpectedRevision,
            request.Revision,
            Convert.ToHexString(SHA256.HashData(bytes)));
        pending = intent; // bounded in-memory intent; not a durable activation journal
        try
        {
            var reply = Exchange(request, bytes);
            if (reply.OperationStatus != 0)
            {
                pending = null;
                observation = reply;
                if (!PreserveConfirmedStageOnFailure || confirmedStage != reply.StagedRevision)
                    confirmedStage = null;
                throw new DriverOperationException(reply); // transport succeeded, valid definite operation failure
            }
            ExperimentalDriverWire.ValidateAcknowledgment(reply, request);
            observation = reply;
            pending = null;
            confirmedStage = request.Command == DriverCommand.Stage ? request.Revision : null;
            return reply;
        }
        catch (DriverOperationException)
        {
            throw;
        }
        catch (Exception e)
        {
            observation = null;
            confirmedStage = null;
            throw new DriverOutcomeUnknownException(e);
        }
    }

    public DriverReconciliation ReconcileUncertainMutation()
    {
        lock (sync)
        {
            CheckOpen();
            var mutation = pending ?? throw new InvalidOperationException("No uncertain mutation.");
            var actual = QueryCore(); // one read; never retries the mutation
            bool desired = mutation.Command switch
            {
                DriverCommand.Stage => actual.Revision == mutation.ExpectedRevision && actual.StagedRevision == mutation.Revision,
                DriverCommand.Activate => actual.Revision == mutation.Revision && actual.StagedRevision == 0 && actual.State == ExperimentalDriverState.Experimental,
                DriverCommand.Abort => actual.Revision == mutation.ExpectedRevision && actual.StagedRevision == 0,
                DriverCommand.Stop => actual.Revision == mutation.ExpectedRevision && actual.StagedRevision == 0 && actual.State == ExperimentalDriverState.Stopped,
                _ => false
            };
            var kind = desired ? DriverReconciliationKind.RequestedStateObserved :
                actual.Revision == mutation.ExpectedRevision && actual.StagedRevision == 0 ? DriverReconciliationKind.PriorRevisionObserved : DriverReconciliationKind.Unresolved;
            // Revision-only Query cannot prove payload/driver-instance identity. Retain the intent and
            // keep mutations quarantined, even if the target revision is now visible. No relay authorization.
            return new(kind, mutation, actual);
        }
    }

    private ExperimentalDriverReply Exchange(DriverRequest request, byte[] bytes)
    {
        DriverTransportResult result = transport.Exchange(bytes);
        if (!result.Success)
            throw new IOException($"DeviceIoControl transport failed (Win32 {result.Win32Error}).");
        if (result.Win32Error != 0 || result.BytesReturned != ReplyByteCount || result.Output is null || result.Output.Length != ReplyByteCount)
            throw new InvalidDataException("Invalid DeviceIoControl reply length/result.");
        return DecodeResponse(result.Output, request);
    }
    private void Ready(ulong expected)
    {
        CheckOpen();
        if (pending is not null)
            throw new InvalidOperationException("Uncertain mutation remains quarantined; only Query/reconciliation is permitted.");
        if (observation is null || observation.Revision != expected)
            throw new InvalidOperationException("A matching successful driver Query/acknowledgment is required.");
    }
    private void RequireKnownStage(ulong revision)
    {
        if (confirmedStage != revision || observation!.StagedRevision != revision)
            throw new InvalidOperationException("Candidate was not acknowledged by this session.");
    }
    private ulong NewId() => checked(++nextId);
    private void CheckOpen() => ObjectDisposedException.ThrowIf(disposed, this);
    public void Dispose()
    {
        lock (sync)
        {
            if (!disposed)
            {
                disposed = true;
                observation = null;
                confirmedStage = null;
                transport.Dispose();
            }
        }
    }
}
