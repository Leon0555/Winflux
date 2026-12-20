using AppRoute.Contracts;
using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace AppRoute.Service;

// Only application-originated queries addressed to a known resolver use this path.
// Never derive a proxy destination from the DNS question or the HTTP response.
internal sealed partial class ProtectedDns : IDisposable
{
    internal static readonly FrozenDictionary<IPAddress, string> Hosts = new Dictionary<IPAddress, string>
    {
        [IPAddress.Parse("119.29.29.29")] = "doh.pub",
        [IPAddress.Parse("223.5.5.5")] = "dns.alidns.com",
        [IPAddress.Parse("223.6.6.6")] = "dns.alidns.com"
    }.ToFrozenDictionary();

    private sealed class Pool(HttpClient client)
    {
        internal readonly HttpClient Client = client;
        internal int Users;
        internal long LastUsed;
    }

    private readonly Dictionary<(Guid Publication, Guid Proxy, string Host), Pool> clients = new();
    private readonly DnsTransactions transactions = new();
    private bool closed;
    partial void TunnelOpened();
    partial void Count(string provider, ushort type, string status);

    // Do not accumulate every previous snapshot, or evict a tunnel while the old
    // rule still has a request in flight. One current plan can use two providers per proxy.
    private Pool Rent(Guid publication, DailyUpstream upstream, string host)
    {
        lock (clients)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var key = (publication, upstream.Id, host);
            if (!clients.TryGetValue(key, out var pool))
            {
                pool = new Pool(CreateClient(upstream, host));
                clients.Add(key, pool);
            }
            pool.Users++;
            pool.LastUsed = Environment.TickCount64;
            return pool;
        }
    }

    private void Release(Pool pool)
    {
        lock (clients)
        {
            pool.Users--;
            while (clients.Count > DailyRoutingProtocol.MaxUpstreams * 2)
            {
                var inactive = clients.Where(x => x.Value.Users == 0).OrderBy(x => x.Value.LastUsed).FirstOrDefault();
                if (inactive.Value == null)
                    break;
                clients.Remove(inactive.Key);
                inactive.Value.Client.Dispose();
            }
        }
    }

    private HttpClient CreateClient(DailyUpstream upstream, string host)
    {
        // Only this socket factory can create a connection. Leave server authentication intact.
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxConnectionsPerServer = 4,
            MaxResponseHeadersLength = 16,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            SslOptions = new SslClientAuthenticationOptions { CertificateRevocationCheckMode = X509RevocationMode.Online },
            ConnectCallback = async (request, ct) =>
            {
                if (request.DnsEndPoint.Host != host || request.DnsEndPoint.Port != 443)
                    throw new InvalidDataException("unexpected endpoint");
                var tunnel = await UpstreamConnector.ConnectDailyAsync(upstream, host, 443, TimeSpan.FromSeconds(3), ct);
                TunnelOpened();
                // The CONNECT or SOCKS5 tunnel owns a stream which closes its
                // socket on disposal. The HTTP connection pool assumes ownership of this stream.
                return tunnel.Stream;
            }
        };
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 4096
        };
    }

    internal Task<byte[]> Lookup(Guid publication, DailyRoute path, IPAddress resolver, DnsMessage query, CancellationToken stop)
    {
        if (!Hosts.TryGetValue(resolver, out var host))
            throw new InvalidDataException("unknown resolver");
        var upstream = path.Upstream;
        var endpoint = new DnsTransactions.Endpoint(upstream.Id, host, upstream.Ipv4, upstream.Port, upstream.Kind);
        return transactions.Run(publication, path.RuleId, endpoint, query,
            () => Fetch(publication, upstream, endpoint, query, stop));
    }

    private async Task<byte[]> Fetch(Guid publication, DailyUpstream upstream, DnsTransactions.Endpoint endpoint, DnsMessage query, CancellationToken stop)
    {
        var host = endpoint.Provider;
        if (transactions.Deferred(endpoint, DateTimeOffset.UtcNow))
        {
            Count(host, query.Type, "deferred");
            throw new IOException("resolver cooldown");
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
        budget.CancelAfter(2700);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/dns-query")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new ByteArrayContent(query.Wire)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
        using var response = await Send(publication, upstream, host, request, budget.Token);
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.StatusCode == HttpStatusCode.ServiceUnavailable && response.Headers.RetryAfter != null)
            transactions.Defer(endpoint, response.Headers.RetryAfter, DateTimeOffset.UtcNow);
        if (response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/dns-message", StringComparison.OrdinalIgnoreCase))
        {
            Count(host, query.Type, "http" + (int)response.StatusCode);
            throw new IOException("resolver response");
        }
        byte[] answer = await response.Content.ReadAsByteArrayAsync(budget.Token);
        if (!query.Matches(answer))
        {
            Count(host, query.Type, answer.Length > query.Capacity ? "oversize" : "mismatch");
            throw new InvalidDataException("answer mismatch");
        }
        Count(host, query.Type, "dns" + (answer[3] & 15));
        return answer;
    }

    private async Task<HttpResponseMessage> Send(Guid publication, DailyUpstream upstream, string host,
        HttpRequestMessage request, CancellationToken cancellation)
    {
        var pool = Rent(publication, upstream, host);
        try
        {
            return await pool.Client.SendAsync(request, cancellation);
        } // response is buffered before return
        finally
        {
            Release(pool);
        }
    }

    public void Dispose()
    {
        lock (clients)
        {
            closed = true;
            foreach (var pool in clients.Values)
                pool.Client.Dispose();
            clients.Clear();
        }
    }
}
