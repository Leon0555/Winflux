using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace AppRoute.Service;

// No answer cache. Coalesce only overlapping identical questions within a single
// application rule, provider, proxy and publication, then restore each request's ID.
internal sealed class DnsTransactions
{
    internal readonly record struct Endpoint(Guid Upstream, string Provider, string Host, int Port, AppRoute.Contracts.ExperimentalProxyKind Kind);
    private readonly record struct Key(Guid Publication, Guid Rule, Endpoint Endpoint, string Query);
    private readonly ConcurrentDictionary<Endpoint, DateTimeOffset> blockedUntil = new();
    private readonly ConcurrentDictionary<Key, Lazy<Task<byte[]>>> running = new();
    private int grouped;
    internal int Grouped => Volatile.Read(ref grouped);
    internal int Active => running.Count;

    internal void Defer(Endpoint endpoint, RetryConditionHeaderValue? retry, DateTimeOffset now)
    {
        var duration = retry?.Delta ?? (retry?.Date is { } date ? date - now : TimeSpan.FromSeconds(5));
        if (duration <= TimeSpan.Zero)
            duration = TimeSpan.FromSeconds(1);
        var until = duration >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + duration;
        blockedUntil.AddOrUpdate(endpoint, until, (_, old) => old > until ? old : until);
    }

    internal bool Deferred(Endpoint endpoint, DateTimeOffset now)
    {
        if (!blockedUntil.TryGetValue(endpoint, out var until))
            return false;
        if (now < until)
            return true;
        blockedUntil.TryRemove(new(endpoint, until));
        return false;
    }

    internal async Task<byte[]> Run(Guid publication, Guid rule, Endpoint endpoint, DnsMessage message, Func<Task<byte[]>> lookup)
    {
        var key = new Key(publication, rule, endpoint,
            Convert.ToHexString(SHA256.HashData(message.Wire.AsSpan(2))));
        var proposed = new Lazy<Task<byte[]>>(lookup, LazyThreadSafetyMode.ExecutionAndPublication);
        var current = running.GetOrAdd(key, proposed);
        if (!ReferenceEquals(current, proposed))
            Interlocked.Increment(ref grouped);
        byte[] shared;
        try
        {
            shared = await current.Value;
        }
        finally
        {
            running.TryRemove(new(key, current));
        }
        if (ReferenceEquals(current, proposed))
            return shared;
        byte[] reply = shared.ToArray();
        message.Wire.AsSpan(0, 2).CopyTo(reply);
        if (!message.Matches(reply))
            throw new InvalidDataException("concurrent question mismatch");
        return reply;
    }
}
