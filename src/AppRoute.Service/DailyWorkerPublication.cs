using System.Security.Cryptography;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed record DailyPublishCommand(string Schema, Guid RequestId, DailyPrepareRequest Candidate)
{
    internal const string CurrentSchema = "Winflux.Daily.PublishOriginal.v1";
}
internal sealed record DailyPublishReply(string Schema, Guid RequestId, Guid? OperationId, Guid RunId, Guid InstanceId,
    Guid PublicationId, ulong NativeRevision, long SavedRevision, string Outcome, string StageTemplateSha256);
internal sealed record DailyPublishedOriginal(RoutePublication Publication, ExperimentalDriverReply Native);

// Called on the existing owner control thread. No process/device factory, background worker,
// listener, or public Apply entry. Duplicate callers observe the same original retained task.
internal sealed class DailyWorkerPublication(DailyPreparationBoundary preparation, RoutePublications maps,
    DailyDriverSession session, Action verifyOriginal, Action<RoutePublication> selectJournal, Action pauseAdmissions)
{
    internal const int Capacity = 32, MaximumReplyBytes = 4096;
    private readonly object sync = new();
    private readonly Dictionary<Guid, (string Hash, Task<DailyPublishReply> Task)> requests = new();
    private bool busy;
    private int flags, quarantined;
    private DailyPublishedOriginal? current;
    internal DailyPublishedOriginal? Current => Volatile.Read(ref current);
    internal bool Quarantined => Volatile.Read(ref quarantined) != 0;
    internal void RequestStop() => Interlocked.Or(ref flags, 1);
    internal Task<DailyPublishReply> Publish(byte[] body)
    {
        var command = ParseCommand(body);
        string hash = Convert.ToHexString(SHA256.HashData(body));
        TaskCompletionSource<DailyPublishReply> completion;
        lock (sync)
        {
            if (requests.TryGetValue(command.RequestId, out var prior))
            {
                if (prior.Hash != hash)
                    throw new InvalidDataException("Private publication request ID conflict.");
                return prior.Task;
            }
            if (busy)
                throw new InvalidOperationException("Original publication still pending.");
            if (requests.Count == Capacity)
                throw new InvalidOperationException("Private publication reply capacity reached.");
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            requests.Add(command.RequestId, (hash, completion.Task));
            busy = true;
        }
        // Execute synchronously on the caller's original control thread, not on a new worker.
        try
        {
            completion.SetResult(Execute(command));
        }
        catch (Exception error)
        {
            completion.SetException(error);
        }
        finally
        {
            lock (sync)
                busy = false;
        }
        return completion.Task;
    }
    private DailyPublishReply Execute(DailyPublishCommand command)
    {
        var request = command.Candidate;
        if ((Volatile.Read(ref flags) & 1) != 0)
            return Reply(command, "StopPending");
        if (Quarantined)
            return Reply(command, "Unknown");
        DailyPreparedOriginal prepared;
        try
        {
            prepared = preparation.PrepareOriginal(RoutingStore.Bytes(request));
            verifyOriginal();
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            return Reply(command, "Refused");
        }
        catch
        {
            Quarantine();
            return Reply(command, "Unknown");
        }
        var candidate = prepared.Publication;
        if ((Volatile.Read(ref flags) & 1) != 0)
            return Reply(command, "StopPending");
        Interlocked.And(ref flags, 1); // Preserve a latched run Stop; clear previous admission bit.
        try
        {
            selectJournal(candidate);
            var observed = session.Publish(candidate, request.ExpectedNativeRevision, request.ExpectedPublicationId, () =>
            {
                if ((Volatile.Read(ref flags) & 1) != 0)
                    throw new DailyStageStopVetoException();
                verifyOriginal();
                maps.ArmOriginal(candidate); // Native context can arrive before Activate ack/Query.
                while (true)
                {
                    int before = Volatile.Read(ref flags);
                    if ((before & 1) != 0)
                        throw new DailyStageStopVetoException();
                    if (Interlocked.CompareExchange(ref flags, before | 2, before) == before)
                        break;
                } // Stop after this admission point is an in-flight operation, never cancellation.
            });
            verifyOriginal();
            maps.Published(candidate);
            Volatile.Write(ref current, new(candidate, observed));
            return Reply(command, (Volatile.Read(ref flags) & 1) != 0 ? "StopPending" : "NativeReadback");
        }
        catch (DriverOperationException)
        {
            if ((Volatile.Read(ref flags) & 1) == 0 &&
                session.ProveUnchanged(request.ExpectedNativeRevision, request.ExpectedPublicationId, verifyOriginal, () => (Volatile.Read(ref flags) & 1) != 0))
            {
                try
                {
                    verifyOriginal();
                    if ((Volatile.Read(ref flags) & 1) != 0)
                        throw new OperationCanceledException();
                    maps.Rejected(candidate);
                    return Reply(command, "RejectedUnchanged");
                }
                catch { }
            }
            Quarantine();
            return Reply(command, "Unknown");
        }
        catch
        {
            Quarantine();
            return Reply(command, (Volatile.Read(ref flags) & 1) != 0 ? "StopPending" : "Unknown");
        }
    }
    private void Quarantine()
    {
        Volatile.Write(ref quarantined, 1);
        try
        {
            pauseAdmissions();
        }
        catch { }
    }
    internal static DailyPublishCommand ParseCommand(byte[] body)
    {
        var command = RoutingStore.Parse<DailyPublishCommand>(body);
        if (command.Schema != DailyPublishCommand.CurrentSchema ||
            command.RequestId == Guid.Empty || command.Candidate is null ||
            command.Candidate.Schema != DailyPrepareRequest.CurrentSchema ||
            command.Candidate.StageTemplate?.Length != DailyDriverWire.StageBytes)
            throw new InvalidDataException("Invalid original-worker publication command.");
        return command;
    }
    internal static DailyPublishReply Reply(DailyPublishCommand command, string outcome)
    {
        var p = command.Candidate;
        return new(
            "Winflux.Daily.PublishReply.v1",
            command.RequestId,
            p.OperationId,
            p.RunId,
            p.InstanceId,
            p.PublicationId,
            p.NativeRevision,
            p.SavedRevision,
            outcome,
            Convert.ToHexString(SHA256.HashData(p.StageTemplate)));
    }
    internal static void ValidateReply(DailyPublishReply reply, DailyPublishCommand original)
    {
        var p = original.Candidate;
        if (reply.Schema != "Winflux.Daily.PublishReply.v1" ||
            reply.RequestId != original.RequestId || reply.OperationId != p.OperationId ||
            reply.RunId != p.RunId || reply.InstanceId != p.InstanceId || reply.PublicationId != p.PublicationId ||
            reply.NativeRevision != p.NativeRevision || reply.SavedRevision != p.SavedRevision ||
            reply.StageTemplateSha256 != Convert.ToHexString(SHA256.HashData(p.StageTemplate)) ||
            reply.Outcome is not ("NativeReadback" or "RejectedUnchanged" or "Unknown" or "StopPending" or "Refused" or "Pending"))
            throw new InvalidDataException("Uncorrelated private publication reply.");
    }
}

internal static class DailyPublicationFrames
{
    // Reuses original bounded private framing. Deadline observes only the reply, never cancels
    // or disposes a submitted operation. Production command-loop/reply multiplexing is separate.
    // dispatch must enqueue on the original control owner and return its task promptly for the
    // observation limit to apply; synchronous Publish itself is intentionally not a queue.
    internal static async Task HandleOnceAsync(Stream input, Stream output, Func<byte[], Task<DailyPublishReply>> dispatch, TimeSpan? observationLimit = null)
    {
        byte[] body = await WireProtocol.ReadFrameAsync(input, CancellationToken.None);
        var command = DailyWorkerPublication.ParseCommand(body);
        Task<DailyPublishReply> original = dispatch(body);
        DailyPublishReply reply;
        try
        {
            reply = observationLimit is { } limit ? await original.WaitAsync(limit) : await original;
        }
        catch (TimeoutException)
        {
            reply = DailyWorkerPublication.Reply(command, "Pending");
        }
        DailyWorkerPublication.ValidateReply(reply, command);
        if (RoutingStore.Bytes(reply).Length > DailyWorkerPublication.MaximumReplyBytes)
            throw new InvalidDataException("Private publication reply bound exceeded.");
        await BrokerPrivateFrames.WriteAsync(output, reply);
    }
}
