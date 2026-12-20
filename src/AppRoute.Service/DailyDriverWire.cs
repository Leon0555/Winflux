using System.Buffers.Binary;

namespace AppRoute.Service;

internal static class DailyDriverWire
{
    internal const int StageBytes = 33192, ReplyBytes = 104, ContextBytes = 72;
    internal static byte[] TokenBytes(Guid value) => Convert.FromHexString(value.ToString("N"));
    internal static Guid ReadToken(ReadOnlySpan<byte> bytes) => bytes.Length == 16 ? Guid.ParseExact(Convert.ToHexString(bytes), "N") : throw new InvalidDataException("Token length.");
    internal static byte[] Encode(DriverRequest request)
    {
        if ((request.Command == DriverCommand.Stage) != (request.PublicationId != Guid.Empty))
            throw new ArgumentException("Only Stage requires publication token.");
        byte[] legacy = ExperimentalDriverWire.Encode(request with
        {
            PublicationId = Guid.Empty
        });
        byte[] data = new byte[request.Command == DriverCommand.Stage ? StageBytes : 48];
        legacy.CopyTo(data, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), (uint)data.Length);
        if (request.Command == DriverCommand.Stage)
            TokenBytes(request.PublicationId).CopyTo(data, 33176);
        return data;
    }
    internal static ExperimentalDriverReply Decode(byte[] data, DriverRequest request, uint capabilities = 7)
    {
        uint U32(int n) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(n));
        ulong U64(int n) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(n));
        if (capabilities is not (7 or 15) ||
            data.Length != ReplyBytes || U32(0) != 0x31525241 ||
            BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4)) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6)) != 2 || U32(8) != ReplyBytes ||
            U32(12) != (uint)request.Command || U64(16) != request.RequestId || U64(24) != request.ExpectedRevision ||
            U32(40) != 0 || U32(44) != 0 || U32(56) != capabilities || U32(60) != 0)
            throw new InvalidDataException("Exact ABI 1.2 reply required.");
        ulong active = U64(32), staged = U64(64);
        Guid a = ReadToken(data.AsSpan(72, 16)), s = ReadToken(data.AsSpan(88, 16));
        uint state = U32(52);
        if (state > 3 ||
            (active == 0) != (a == Guid.Empty) || (staged == 0) != (s == Guid.Empty) || staged != 0 && (staged <= active ||
            s == a) || state == 0 && (active != 0 || staged != 0) || state == 1 && staged == 0 ||
            state == 2 && active == 0)
            throw new InvalidDataException("Invalid publication identity/state.");
        return new(U32(48), active, (ExperimentalDriverState)state, capabilities, staged, a, s);
    }
}

// Reuses the owned, serialized low-level control/intent/reconciliation engine. No real device is
// opened here. A caller must supply one exclusively held transport for this run/driver instance.
internal sealed class DailyStageStopVetoException : OperationCanceledException;
internal sealed class DailyDriverSession : IDisposable
{
    private readonly object sync = new();
    private readonly ExperimentalDriverControlSession control;
    private bool uncertain;
    private bool knownStageStop, activateAttempted, stopAttempted;
    private uint? capabilities;
    private bool rejectedActivate;
    private bool abortAttempted;
    internal uint? Capabilities
    {
        get
        {
            lock (sync)
                return capabilities;
        }
    }
    private DailyPublication? last;
    private ulong expectedRevision;
    private Guid expectedPublication;
    internal DailyDriverSession(IExperimentalDriverTransport transport, Action<DriverRequest, byte[]>? journal = null) => control = new(transport)
    {
        EncodeRequest = DailyDriverWire.Encode,
        DecodeResponse = Decode,
        ReplyByteCount = DailyDriverWire.ReplyBytes,
        BeforeMutation = journal,
        PreserveConfirmedStageOnFailure = true
    };
    private ExperimentalDriverReply Decode(byte[] bytes, DriverRequest request)
    {
        uint mask = capabilities ?? (request.Command == DriverCommand.Query && bytes.Length == DailyDriverWire.ReplyBytes ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(56)) : 0);
        var reply = DailyDriverWire.Decode(bytes, request, mask);
        if (reply.OperationStatus == 0)
            capabilities ??= mask;
        return reply;
    }
    internal ExperimentalDriverReply Query()
    {
        lock (sync)
            return control.Query();
    }
    internal DriverReconciliation Reconcile()
    {
        lock (sync)
        {
            var result = control.ReconcileUncertainMutation();
            var actual = result.Observation;
            var p = last ?? throw new InvalidOperationException();
            bool prior = actual.Revision == expectedRevision &&
                actual.ActivePublicationId == expectedPublication && actual.StagedRevision == 0 &&
                actual.StagedPublicationId == Guid.Empty;
            bool desired = result.Mutation.Command == DriverCommand.Stage ? actual.Revision == expectedRevision &&
                actual.ActivePublicationId == expectedPublication && actual.StagedRevision == p.NativeRevision &&
                actual.StagedPublicationId == p.Token : actual.Revision == p.NativeRevision &&
                actual.ActivePublicationId == p.Token && actual.StagedRevision == 0 && actual.StagedPublicationId == Guid.Empty;
            return result with
            {
                Kind = desired ? DriverReconciliationKind.RequestedStateObserved : prior ? DriverReconciliationKind.PriorRevisionObserved : DriverReconciliationKind.Unresolved
            }; // Observation only; never unquarantine/replay.
        }
    }
    internal ExperimentalDriverReply Publish(DailyPublication candidate, ulong expected, Guid expectedToken, Action beforeActivate)
    {
        lock (sync)
        {
            if (uncertain || knownStageStop || stopAttempted || candidate.NativeRevision != expected + 1)
                throw new InvalidOperationException("Publication session quarantined or revision is not next.");
            last = candidate;
            expectedRevision = expected;
            expectedPublication = expectedToken;
            knownStageStop = false;
            activateAttempted = false;
            rejectedActivate = false;
            abortAttempted = false;
            bool activateReturned = false;
            try
            {
                var before = control.Query();
                Match(before, expected, expectedToken, 0, Guid.Empty);
                if (before.State != (expected == 0 ? ExperimentalDriverState.Idle : ExperimentalDriverState.Experimental))
                    throw new InvalidDataException("Matching identity is not a running/clean native state.");
                var staged = control.StagePublication(candidate.Policy, expected, candidate.NativeRevision, candidate.Token);
                Match(staged, expected, expectedToken, candidate.NativeRevision, candidate.Token);
                if (staged.State is not (ExperimentalDriverState.Staged or ExperimentalDriverState.Experimental))
                    throw new InvalidDataException("Candidate is not staged on a usable native state.");
                var prepared = control.Query();
                Match(prepared, expected, expectedToken, candidate.NativeRevision, candidate.Token);
                if (prepared.State is not (ExperimentalDriverState.Staged or ExperimentalDriverState.Experimental))
                    throw new InvalidDataException("Candidate readback is not usable.");
                try
                {
                    beforeActivate();
                }
                catch (DailyStageStopVetoException)
                {
                    knownStageStop = expected > 0 && staged.State == ExperimentalDriverState.Experimental && prepared.State == ExperimentalDriverState.Experimental;
                    throw;
                }
                activateAttempted = true; // Admission is conservative even if local intent persistence fails.
                var ack = control.Activate(expected, candidate.NativeRevision);
                activateReturned = true;
                Match(ack, candidate.NativeRevision, candidate.Token, 0, Guid.Empty);
                var final = control.Query();
                Match(final, candidate.NativeRevision, candidate.Token, 0, Guid.Empty);
                if (final.State != ExperimentalDriverState.Experimental)
                    throw new InvalidDataException("Publication not active.");
                return final;
            }
            catch (DailyStageStopVetoException) when (knownStageStop && !activateAttempted && control.UncertainMutation is null)
            {
                throw;
            }
            catch (DriverOperationException failure) when (capabilities == 15 &&
                expected > 0 && activateAttempted && !activateReturned && control.UncertainMutation is null &&
                failure.Reply.Capabilities == 15 &&
                failure.Reply.OperationStatus is 0xC00000BB or 0xC000009A or 0x80000011)
            {
                try
                {
                    Match(failure.Reply, expected, expectedToken, candidate.NativeRevision, candidate.Token);
                    if (failure.Reply.State != ExperimentalDriverState.Experimental)
                        throw new InvalidDataException();
                    rejectedActivate = true;
                }
                catch
                {
                    uncertain = true;
                }
                throw;
            }
            catch
            {
                uncertain = true;
                throw;
            }
        }
    }
    internal bool ProveUnchanged(ulong revision, Guid token, Action? verifyOriginal = null, Func<bool>? stopping = null)
    {
        lock (sync)
        {
            if (stopAttempted || knownStageStop || abortAttempted || capabilities == 15 && activateAttempted && !rejectedActivate)
                return false;
            try
            {
                if (rejectedActivate)
                {
                    if (uncertain ||
                        capabilities != 15 || last is null || verifyOriginal is null || stopping is null ||
                        revision != expectedRevision || token != expectedPublication || control.UncertainMutation is not null ||
                        stopping())
                        return false;
                    var staged = control.Query();
                    Match(staged, revision, token, last.NativeRevision, last.Token);
                    if (staged.State != ExperimentalDriverState.Experimental)
                        throw new InvalidDataException();
                    verifyOriginal?.Invoke();
                    if (stopping?.Invoke() == true)
                        return false;
                    abortAttempted = true;
                    var ack = control.Abort(revision, last.NativeRevision);
                    Match(ack, revision, token, 0, Guid.Empty);
                    if (ack.State != ExperimentalDriverState.Experimental)
                        throw new InvalidDataException();
                }
                var value = control.Query();
                Match(value, revision, token, 0, Guid.Empty);
                if (control.UncertainMutation is not null || value.State != ExperimentalDriverState.Experimental || stopping?.Invoke() == true)
                    return false;
                verifyOriginal?.Invoke();
                uncertain = false;
                rejectedActivate = false;
                abortAttempted = false;
                return true;
            }
            catch
            {
                uncertain = true;
                return false;
            }
        }
    }
    internal ExperimentalDriverReply StopConfirmed(ulong revision, Guid token)
    {
        lock (sync)
        {
            if (uncertain || stopAttempted || control.UncertainMutation is not null)
                throw new IOException("Uncertain original publication retained; no speculative Stop.");
            try
            {
                ulong staged = 0;
                Guid stagedToken = Guid.Empty;
                if (knownStageStop)
                {
                    if (activateAttempted || last is null || revision != expectedRevision || token != expectedPublication)
                        throw new InvalidDataException("Original staged Stop lineage differs.");
                    staged = last.NativeRevision;
                    stagedToken = last.Token;
                    Match(control.LastObservation ?? throw new InvalidDataException(), revision, token, staged, stagedToken);
                }
                var before = control.Query();
                Match(before, revision, token, staged, stagedToken);
                if (before.State != ExperimentalDriverState.Experimental)
                    throw new InvalidDataException("Original active Stop state differs.");
                stopAttempted = true;
                var ack = control.Stop(revision);
                Match(ack, revision, token, 0, Guid.Empty);
                var final = control.Query();
                Match(final, revision, token, 0, Guid.Empty);
                if (ack.State != ExperimentalDriverState.Stopped || final.State != ExperimentalDriverState.Stopped)
                    throw new InvalidDataException("Native Stop not confirmed.");
                knownStageStop = false;
                return final;
            }
            catch
            {
                uncertain = true;
                throw;
            }
        }
    }
    private static void Match(ExperimentalDriverReply value, ulong revision, Guid token, ulong staged, Guid stagedToken)
    {
        if (value.Revision != revision || value.ActivePublicationId != token || value.StagedRevision != staged || value.StagedPublicationId != stagedToken)
            throw new InvalidDataException("Publication readback mismatch.");
    }
    public void Dispose() => control.Dispose();
}
