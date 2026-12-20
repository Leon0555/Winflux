using System.Security.Cryptography;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

// One outstanding original-owner operation; bounded retained IDs are never evicted/replayed.
internal sealed class DailyHostPublicationQueue
{
    private readonly object sync = new();
    private readonly Dictionary<Guid, (string Hash, Task<DailyPublishReply> Task)> retained = new();
    private (byte[] Body, TaskCompletionSource<DailyPublishReply> Completion)? pending;
    private bool busy, closed;
    internal readonly AutoResetEvent Wake = new(false);
    internal bool Busy
    {
        get
        {
            lock (sync)
                return busy;
        }
    }
    internal Task<DailyPublishReply> Submit(byte[] body)
    {
        body = body.ToArray();
        var command = DailyWorkerPublication.ParseCommand(body);
        string hash = Convert.ToHexString(SHA256.HashData(body));
        lock (sync)
        {
            if (retained.TryGetValue(command.RequestId, out var old))
            {
                if (old.Hash != hash)
                    throw new InvalidDataException("Publication ID conflict.");
                return old.Task;
            }
            if (closed || busy || retained.Count == DailyWorkerPublication.Capacity)
                throw new InvalidOperationException("Original publication queue unavailable.");
            var completion = new TaskCompletionSource<DailyPublishReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            retained.Add(command.RequestId, (hash, completion.Task));
            pending = (body, completion);
            busy = true;
            Wake.Set();
            return completion.Task;
        }
    }
    internal void Execute(DailyWorkerPublication owner)
    {
        (byte[] Body, TaskCompletionSource<DailyPublishReply> Completion)? work;
        lock (sync)
        {
            work = pending;
            pending = null;
        }
        if (work is not { } item)
            return;
        try
        {
            item.Completion.TrySetResult(owner.Publish(item.Body).GetAwaiter().GetResult());
        }
        catch (Exception error)
        {
            item.Completion.TrySetException(error);
        }
        finally
        {
            lock (sync)
                busy = false;
        }
    }
    internal void Close()
    {
        lock (sync)
        {
            closed = true;
            if (pending is { } item)
            {
                pending = null;
                busy = false;
                item.Completion.TrySetResult(DailyWorkerPublication.Reply(DailyWorkerPublication.ParseCommand(item.Body), "StopPending"));
            }
            Wake.Set();
        }
    }
}

internal sealed class DailyWorkerCommandReader(
    Guid run,
    Func<byte[], Task<DailyPublishReply>> submit,
    Func<DailyPublishReply, Task> reply,
    Action stop,
    Func<Task> unknown,
    TimeSpan? observationLimit = null)
{
    private readonly object sync = new();
    private readonly List<Task> responses = [];
    private bool ended;
    private int revoked;
    private void Revoke()
    {
        if (Interlocked.Exchange(ref revoked, 1) == 0)
            stop();
    }
    internal async Task RunAsync(Stream input)
    {
        try
        {
            while (true)
            {
                byte[] body = await WireProtocol.ReadFrameAsync(input, CancellationToken.None);
                lock (sync)
                    if (ended)
                        return;
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.TryGetProperty("kind", out _))
                {
                    var command = ExperimentalProtocol.Parse<WorkerCommand>(body);
                    if (command.Kind != "stop" || command.RunId != run || command.DurationSeconds is not null || command.Configuration is not null)
                        throw new InvalidDataException();
                    break; // Existing single Stop remains accepted.
                }
                var publish = DailyWorkerPublication.ParseCommand(body);
                if (publish.Candidate.RunId != run)
                    throw new InvalidDataException();
                Task response;
                lock (sync)
                {
                    if (ended)
                        return;
                    if (responses.Count == 64)
                        throw new InvalidDataException("Private command budget exceeded.");
                    Task<DailyPublishReply> original;
                    try
                    {
                        original = submit(body);
                    } // Queue only: never native work on reader.
                    catch (InvalidOperationException)
                    {
                        original = Task.FromResult(DailyWorkerPublication.Reply(publish, "Refused"));
                    }
                    response = Respond(original, publish);
                    responses.Add(response);
                }
                // Failed output is a channel failure; publication Unknown is only an operation result.
                _ = response.ContinueWith(t =>
                {
                    _ = t.Exception;
                    Revoke();
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }
        catch (EndOfStreamException) { }
        catch
        {
            Revoke();
            await unknown();
        }
        finally
        {
            lock (sync)
                ended = true;
            Revoke();
        }
    }
    private async Task Respond(Task<DailyPublishReply> original, DailyPublishCommand command)
    {
        DailyPublishReply value;
        try
        {
            value = await original.WaitAsync(observationLimit ?? TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException)
        {
            await reply(DailyWorkerPublication.Reply(command, "Pending"));
            value = await original; // Late reply retains the same call; no cancellation or dispatch.
        }
        DailyWorkerPublication.ValidateReply(value, command);
        await reply(value);
    }
    internal async Task DrainAsync()
    {
        Task[] tasks;
        lock (sync)
        {
            ended = true;
            tasks = responses.ToArray();
        }
        await Task.WhenAll(tasks);
    }
}

// Original broker output reader consumes replies without manufacturing observations/EOF.
internal sealed class DailyWorkerReplyRouter(Guid run)
{
    private readonly object sync = new();
    private readonly Dictionary<Guid, (DailyPublishCommand Command, string Hash, TaskCompletionSource<DailyPublishReply> Completion)> requests = new();
    private bool closed;
    private int received;
    internal Task<DailyPublishReply> Register(byte[] body, out bool fresh)
    {
        var command = DailyWorkerPublication.ParseCommand(body);
        if (command.Candidate.RunId != run)
            throw new InvalidDataException();
        string hash = Convert.ToHexString(SHA256.HashData(body));
        lock (sync)
        {
            if (requests.TryGetValue(command.RequestId, out var old))
            {
                if (old.Hash != hash)
                    throw new InvalidDataException();
                fresh = false;
                return old.Completion.Task;
            }
            if (closed || requests.Count == 32)
                throw new InvalidOperationException();
            var completion = new TaskCompletionSource<DailyPublishReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            requests.Add(command.RequestId, (command, hash, completion));
            fresh = true;
            return completion.Task;
        }
    }
    internal async Task<BrokerWorkerObservation> ReadObservationAsync(Stream input)
    {
        while (true)
        {
            byte[] body = await WireProtocol.ReadFrameAsync(input, CancellationToken.None);
            using var json = JsonDocument.Parse(body);
            if (!json.RootElement.TryGetProperty("schema", out _))
                return BrokerPrivateFrames.ParseObservation(body);
            if (body.Length > DailyWorkerPublication.MaximumReplyBytes)
                throw new InvalidDataException("Private reply bound exceeded.");
            var value = RoutingStore.Parse<DailyPublishReply>(body);
            lock (sync)
            {
                if (++received > 256)
                    throw new InvalidDataException("Private reply budget exceeded.");
                if (!requests.TryGetValue(value.RequestId, out var original))
                    throw new InvalidDataException("Unsolicited publication reply.");
                DailyWorkerPublication.ValidateReply(value, original.Command);
                if (value.Outcome == "Pending")
                    continue; // Exact stale progress cannot downgrade a retained final result.
                if (original.Completion.Task.IsCompleted)
                {
                    if (!original.Completion.Task.IsCompletedSuccessfully || original.Completion.Task.Result != value)
                        throw new InvalidDataException("Conflicting publication reply.");
                }
                else
                    original.Completion.SetResult(value);
            }
        }
    }
    internal void Close()
    {
        lock (sync)
        {
            closed = true;
            foreach (var value in requests.Values)
                value.Completion.TrySetResult(DailyWorkerPublication.Reply(value.Command, "Unknown"));
        }
    }
}
