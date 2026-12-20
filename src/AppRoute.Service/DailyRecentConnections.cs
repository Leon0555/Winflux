using AppRoute.Contracts;

namespace AppRoute.Service;

// Record tolerates brief collection contention with one bounded wait; producers perform no I/O.
internal sealed class DailyRecentConnections
{
    private const int RecordLockTimeoutMilliseconds = 50;
    private readonly object sync = new();
    private readonly Queue<DailyConnection> records = new();
    // Only the current rules, never endpoint credentials or a copy of all publications.
    private sealed record Continuity(Guid Run, long Revision, Dictionary<Guid, long> Since);
    private Continuity? continuity;

    // Called under the broker lock, independently of the packet/record lock. A gap in
    // evidence makes a row historical. It must not change the result of an Apply.
    internal void Applied(DailyRoutingState before, DailyRoutingState after)
    {
        if (after.ApplyPhase != DailyApplyPhase.Confirmed || after.RunId is not Guid id || before.RunId != id ||
           before.ActiveConfiguration is not { } old || after.ActiveConfiguration is not { } next ||
           before.NativeRevision is not long prior || after.NativeRevision is not long revision || revision != prior + 1)
            return;
        var last = Volatile.Read(ref continuity);
        var since = new Dictionary<Guid, long>();
        foreach (var rule in next.Rules.Where(r => r.Enabled && r.Action == ExperimentalAction.Proxy))
        {
            var same = old.Rules.Any(r => r == rule) &&
                old.Upstreams.FirstOrDefault(p => p.Id == rule.UpstreamId) == next.Upstreams.FirstOrDefault(p => p.Id == rule.UpstreamId);
            since[rule.Id] = !same ? revision : last?.Run == id && last.Revision == prior ? last.Since.GetValueOrDefault(rule.Id, prior) : prior;
        }
        Volatile.Write(ref continuity, new Continuity(id, revision, since));
    }
    private Guid epoch = Guid.NewGuid();
    private Guid? run, instance;
    private long sequence;
    private int available, remoteFailed;
    private DateTimeOffset? validUntil;
    internal void Attach(Guid originalRun, Guid originalInstance)
    {
        if (!Monitor.TryEnter(sync))
        {
            Volatile.Write(ref available, 0);
            return;
        }
        try
        {
            if (originalRun == Guid.Empty || originalInstance == Guid.Empty || run is not null)
            {
                Volatile.Write(ref available, 0);
                return;
            }
            if (Volatile.Read(ref available) == 0)
            {
                epoch = Guid.NewGuid();
                sequence = 0;
                records.Clear();
            }
            run = originalRun;
            instance = originalInstance;
            Volatile.Write(ref available, 1);
        }
        catch
        {
            Volatile.Write(ref available, 0);
        }
        finally
        {
            Monitor.Exit(sync);
        }
    }
    internal void Detach(Guid originalRun, Guid originalInstance)
    {
        if (!Monitor.TryEnter(sync))
        {
            Volatile.Write(ref available, 0);
            return;
        }
        try
        {
            if (run == originalRun && instance == originalInstance)
            {
                run = null;
                instance = null;
            }
        }
        finally
        {
            Monitor.Exit(sync);
        }
    }
    internal void Record(Guid originalRun, Guid originalInstance, DailyRoute route, bool succeeded, DateTimeOffset? observedAt = null)
    {
        if (Volatile.Read(ref available) == 0)
            return;
        if (!Monitor.TryEnter(sync, RecordLockTimeoutMilliseconds))
        {
            Volatile.Write(ref available, 0);
            return;
        }
        try
        {
            if (run != originalRun ||
                instance != originalInstance || route.RuleId == Guid.Empty || route.Upstream.Id == Guid.Empty ||
                string.IsNullOrEmpty(route.Executable))
            {
                Volatile.Write(ref available, 0);
                return;
            }
            if (sequence == long.MaxValue)
            {
                epoch = Guid.NewGuid();
                sequence = 0;
                records.Clear();
                Volatile.Write(ref available, 0);
                return;
            }
            var value = new DailyConnection
            {
                Sequence = ++sequence,
                ObservedAt = observedAt ?? DateTimeOffset.UtcNow,
                RunId = originalRun,
                RuleId = route.RuleId,
                Executable = route.Executable,
                UpstreamId = route.Upstream.Id,
                UpstreamName = route.Upstream.Name,
                ValidThroughRevision = route.Revision,
                Action = ExperimentalAction.Proxy,
                Outcome = succeeded ? DailyConnectionOutcome.Succeeded : DailyConnectionOutcome.Failed,
                ReasonCode = succeeded ? null : "relay_connect_failed"
            };
            if (records.Count == 1000)
                records.Dequeue();
            records.Enqueue(value);
        }
        catch
        {
            Volatile.Write(ref available, 0);
        }
        finally
        {
            Monitor.Exit(sync);
        }
    }
    internal void Unavailable() => Volatile.Write(ref available, 0);
    internal void RemoteFailure()
    {
        Volatile.Write(ref remoteFailed, 1);
        Unavailable();
    }
    internal void BeginRemote()
    {
        Unavailable();
        if (!Monitor.TryEnter(sync))
        {
            RemoteFailure();
            return;
        }
        try
        {
            run = null;
            instance = null;
            validUntil = null;
            Volatile.Write(ref remoteFailed, 0);
        }
        finally
        {
            Monitor.Exit(sync);
        }
    }
    internal void RemoteLease(bool ended)
    {
        if (!Monitor.TryEnter(sync))
        {
            Unavailable();
            return;
        }
        try
        {
            validUntil = ended ? null : DateTimeOffset.UtcNow.AddSeconds(4);
        }
        finally
        {
            Monitor.Exit(sync);
        }
    }
    internal DailyConnectionsResult Read(DailyGetConnectionsPayload query)
    {
        lock (sync)
        {
            bool healthy = Volatile.Read(ref available) == 1 && Volatile.Read(ref remoteFailed) == 0 && (validUntil is null || DateTimeOffset.UtcNow < validUntil);
            var current = Volatile.Read(ref continuity);
            DailyConnection Project(DailyConnection row) => current?.Run == row.RunId &&
                current.Since.TryGetValue(row.RuleId, out var first) && row.ValidThroughRevision >= first && row.ValidThroughRevision < current.Revision
                ? row with
                {
                    ValidThroughRevision = current.Revision
                } : row;
            return new()
            {
                Availability = healthy ? DailyConnectionAvailability.Available : DailyConnectionAvailability.Unavailable,
                Epoch = epoch,
                ThroughSequence = healthy && records.Count > 0 ? sequence : 0,
                Connections = healthy ? records.Reverse().Where(r => (query.RuleId is null || r.RuleId == query.RuleId) &&
                    (query.UpstreamId is null || r.UpstreamId == query.UpstreamId)).Take(query.Limit).Select(Project).ToArray() : []
            };
        }
    }
    internal DailyClearConnectionsResult Clear(DailyClearConnectionsPayload clear)
    {
        lock (sync)
        {
            if (clear.Epoch != epoch)
                throw new ExperimentalBrokerException("epoch_conflict");
            if (Volatile.Read(ref available) == 0 || Volatile.Read(ref remoteFailed) != 0 || validUntil is { } until && DateTimeOffset.UtcNow >= until)
                throw new ExperimentalBrokerException("unavailable");
            if (clear.ThroughSequence > sequence)
                throw new ExperimentalBrokerException("invalid_watermark");
            while (records.TryPeek(out var first) && first.Sequence <= clear.ThroughSequence)
                records.Dequeue();
            return new(epoch, clear.ThroughSequence);
        }
    }
}
