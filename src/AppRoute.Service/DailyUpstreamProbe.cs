using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed class DailyUpstreamProbe
{
    internal const string TargetHost = "example.com";
    internal const int TargetPort = 443;
    internal const int TimeoutSeconds = 3;
    private readonly Func<Stream, CancellationToken, Task> verify;
    private readonly TimeSpan timeout;
    internal DailyUpstreamProbe(Func<Stream, CancellationToken, Task>? verify = null, TimeSpan? timeout = null)
    {
        this.verify = verify ?? VerifyHttpsAsync;
        this.timeout = timeout ?? TimeSpan.FromSeconds(TimeoutSeconds);
        if (this.timeout <= TimeSpan.Zero || this.timeout > TimeSpan.FromSeconds(TimeoutSeconds))
            throw new ArgumentException("Probe deadline bound.");
    }
    internal async Task<DailyTestUpstreamResult> TestAsync(DailyUpstream upstream, long revision)
    {
        DailyTestOutcome outcome;
        string? reason = null;
        bool connected = false;
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            await using var tunnel = await UpstreamConnector.ConnectDailyAsync(upstream, TargetHost, TargetPort, timeout, deadline.Token);
            connected = true;
            await verify(tunnel.Stream, deadline.Token);
            outcome = DailyTestOutcome.Succeeded;
        }
        catch (OperationCanceledException)
        {
            outcome = DailyTestOutcome.Unavailable;
            reason = "probe_timeout";
        }
        catch (ProxyLoginRejectedException)
        {
            outcome = DailyTestOutcome.Failed;
            reason = "probe_auth_failed";
        }
        catch (AuthenticationException)
        {
            outcome = DailyTestOutcome.Failed;
            reason = connected ? "probe_tls_failed" : "proxy_tls_failed";
        }
        catch (InvalidDataException)
        {
            outcome = DailyTestOutcome.Failed;
            reason = "probe_response_failed";
        }
        catch (DailyProxyResolutionException)
        {
            outcome = DailyTestOutcome.Failed;
            reason = "probe_dns_failed";
        }
        catch (IOException)
        {
            outcome = DailyTestOutcome.Failed;
            reason = connected ? "probe_io_failed" : "probe_connect_failed";
        }
        catch (System.Net.Sockets.SocketException)
        {
            outcome = DailyTestOutcome.Failed;
            reason = "probe_connect_failed";
        }
        catch
        {
            outcome = DailyTestOutcome.Unavailable;
            reason = "probe_unavailable";
        }
        return new()
        {
            UpstreamId = upstream.Id,
            SavedRevision = revision,
            Kind = upstream.Kind,
            Ipv4 = upstream.Ipv4,
            Port = upstream.Port,
            TestedAt = DateTimeOffset.UtcNow,
            Outcome = outcome,
            ReasonCode = reason
        };
    }
    private static async Task VerifyHttpsAsync(Stream stream, CancellationToken token)
    {
        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = TargetHost }, token);
        await tls.WriteAsync(Encoding.ASCII.GetBytes("HEAD / HTTP/1.1\r\nHost: example.com\r\nConnection: close\r\n\r\n"), token);
        byte[] line = new byte[256];
        int used = 0;
        while (used < line.Length)
        {
            await tls.ReadExactlyAsync(line.AsMemory(used++, 1), token);
            if (used < 2 || line[used - 2] != 13 || line[used - 1] != 10)
                continue;
            string[] status = Encoding.ASCII.GetString(line, 0, used - 2).Split(' ', 3);
            if (status.Length < 2 ||
                status[0] is not ("HTTP/1.0" or "HTTP/1.1") || status[1].Length != 3 || !int.TryParse(status[1], out int code) ||
                code is < 200 or > 299)
                throw new InvalidDataException();
            return;
        }
        throw new InvalidDataException();
    }
}
