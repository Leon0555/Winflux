using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed record DailyRelayItem(Guid Token, ulong Revision, uint Ordinal, bool Succeeded, DateTimeOffset ObservedAt);
internal sealed record DailyRelayBatch(string Schema, Guid RunId, Guid InstanceId, long Sequence, bool Available, DailyRelayItem[] Items);
internal sealed class DailyRelayCapture(Guid run, Guid instance)
{
    internal const int Capacity = 64, BatchLimit = 4, MaximumBytes = 2048;
    private readonly object sync = new();
    private readonly Queue<DailyRelayItem> queue = new();
    private int lost;
    private long batch;
    internal void Record(Guid originalRun, Guid originalInstance, DailyRedirectContext context, bool succeeded)
    {
        if (Volatile.Read(ref lost) != 0)
            return;
        if (!Monitor.TryEnter(sync))
        {
            Interlocked.Exchange(ref lost, 1);
            return;
        }
        try
        {
            if (originalRun != run || originalInstance != instance || queue.Count == Capacity)
            {
                Interlocked.Exchange(ref lost, 1);
                return;
            }
            queue.Enqueue(new(context.Token, context.Revision, context.Ordinal, succeeded, DateTimeOffset.UtcNow));
        }
        catch
        {
            Interlocked.Exchange(ref lost, 1);
        }
        finally
        {
            Monitor.Exit(sync);
        }
    }
    internal JsonElement Encode(bool ending = false)
    {
        try
        {
            long next = batch == long.MaxValue ? batch : ++batch;
            if (next == long.MaxValue)
                Interlocked.Exchange(ref lost, 1);
            DailyRelayItem[] items = [];
            bool healthy = false;
            if (Monitor.TryEnter(sync))
            {
                try
                {
                    healthy = Volatile.Read(ref lost) == 0 && (!ending || queue.Count == 0);
                    if (healthy && !ending)
                    {
                        var copy = new List<DailyRelayItem>();
                        while (copy.Count < BatchLimit && queue.TryDequeue(out var item))
                            copy.Add(item);
                        items = copy.ToArray();
                    }
                }
                finally
                {
                    Monitor.Exit(sync);
                }
            }
            if (!healthy)
                Interlocked.Exchange(ref lost, 1);
            var result = JsonSerializer.SerializeToElement(new DailyRelayBatch("Winflux.Daily.RelayBatch.v1", run, instance, next, healthy, items), RoutingStore.Json);
            if (System.Text.Encoding.UTF8.GetByteCount(result.GetRawText()) > MaximumBytes)
                throw new InvalidDataException();
            return result;
        }
        catch
        {
            Interlocked.Exchange(ref lost, 1);
            return JsonSerializer.SerializeToElement<object?>(null);
        }
    }
}
internal sealed class DailyRelayReceiver(Guid run, Guid instance, DailyConfiguration initial, RecentConnections recent)
{
    private sealed record Map(ulong Revision, DailyRule[] Rules, Dictionary<Guid, DailyUpstream> Upstreams, bool Ready);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Map> maps = new();
    private readonly DailyConfiguration start = RoutingStore.Parse<DailyConfiguration>(RoutingStore.Bytes(initial));
    private IBrokerWorker? owner;
    private ExperimentalHostProcessIdentity? held;
    private int listener;
    private long sequence;
    private int failed;
    private bool attached, ended;
    internal void Register(RoutePublication candidate)
    {
        try
        {
            var config = candidate.Configuration;
            if (!maps.TryAdd(
                candidate.Token,
                new(candidate.NativeRevision, config.Rules.Where(r => r.Enabled).ToArray(), config.Upstreams.ToDictionary(p => p.Id), false)))
                Fail();
        }
        catch
        {
            Fail();
        }
    }
    internal void Fail()
    {
        Interlocked.Exchange(ref failed, 1);
        recent.RemoteFailure();
    }
    internal void Receive(BrokerWorkerObservation message, IBrokerWorker worker)
    {
        if (Volatile.Read(ref failed) != 0)
            return;
        try
        {
            if (ended)
                throw new InvalidDataException();
            if (message.Kind is not ("ready" or "terminal") ||
                message.RunId != run || message.Daily is not { } proof || proof.InstanceId != instance ||
                worker is not IDailyPublicationWorker original)
                throw new InvalidDataException();
            if (owner is null)
            {
                if (message.Kind != "ready" || message.ObservedNativeRevision != 1)
                    throw new InvalidDataException();
                owner = worker;
                held = original.OriginalIdentity;
                listener = proof.ListenerPort;
                if (!maps.TryAdd(proof.PublicationId, new(1, start.Rules.Where(r => r.Enabled).ToArray(), start.Upstreams.ToDictionary(p => p.Id), true)))
                    throw new InvalidDataException();
            }
            if (!ReferenceEquals(owner, worker) ||
                proof.ListenerPort != listener ||
                message.Kind == "ready" &&
                (worker.Completion.IsCompleted || original.OriginalIdentity != held))
                throw new InvalidDataException();
            if (!maps.TryGetValue(proof.PublicationId, out var current) || current.Revision != (ulong)message.ObservedNativeRevision!.Value)
                throw new InvalidDataException();
            if (!current.Ready)
                maps[proof.PublicationId] = current with
                {
                    Ready = true
                }; // Native observer already verified this exact expected candidate/journal.
            if (message.Capture is not { } raw || System.Text.Encoding.UTF8.GetByteCount(raw.GetRawText()) > DailyRelayCapture.MaximumBytes)
                throw new InvalidDataException();
            var batch = RoutingStore.Parse<DailyRelayBatch>(System.Text.Encoding.UTF8.GetBytes(raw.GetRawText()));
            if (batch.Schema != "Winflux.Daily.RelayBatch.v1" ||
                batch.RunId != run || batch.InstanceId != instance || sequence == long.MaxValue ||
                batch.Sequence != sequence + 1 || !batch.Available || batch.Items is null || batch.Items.Length > DailyRelayCapture.BatchLimit ||
                message.Kind == "terminal" && batch.Items.Length != 0)
                throw new InvalidDataException();
            var routes = new List<(DailyRoute Route, DailyRelayItem Item)>();
            foreach (var item in batch.Items)
            {
                if (item is null ||
                    item.Token == Guid.Empty || item.ObservedAt == default ||
                    item.ObservedAt > DateTimeOffset.UtcNow.AddSeconds(5) || !maps.TryGetValue(item.Token, out var map) ||
                    !map.Ready || map.Revision != item.Revision)
                    throw new InvalidDataException();
                routes.Add((RoutePublication.ResolveRule(map.Rules, map.Upstreams, item.Ordinal) with
                {
                    Revision = checked((long)map.Revision)
                }, item));
            }
            if (!attached)
            {
                recent.Attach(run, instance);
                attached = true;
            }
            foreach (var value in routes)
                recent.Record(run, instance, value.Route, value.Item.Succeeded, value.Item.ObservedAt);
            sequence = batch.Sequence;
            recent.RemoteLease(message.Kind == "terminal");
            if (message.Kind == "terminal")
            {
                ended = true;
                recent.Detach(run, instance);
            }
        }
        catch
        {
            Fail();
        } // Capture data never changes original readiness, terminal or Stop verdicts.
    }
}
