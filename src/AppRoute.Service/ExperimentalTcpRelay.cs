using System.Net;
using System.Net.Sockets;
using AppRoute.Contracts;

namespace AppRoute.Service;

public sealed record ExperimentalRelaySettings
{
    public bool ExplicitlyEnabled
    {
        get; init;
    } // false by default; never wired to start_engine
    public ulong Revision
    {
        get; init;
    }
    public Proxy? Upstream
    {
        get; init;
    }
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);
    internal bool ResolveDailyEndpoint
    {
        get; init;
    }
    internal DailyUpstream? DailyEndpoint
    {
        get; init;
    }
}

// One accepted connection only: no listener, device opening or policy activation here.
// Caller owns a trusted experimental snapshot and must cancel sessions before changing it.
public sealed class ExperimentalTcpRelay(ExperimentalRelaySettings settings, IRedirectSocketIo? socketIo = null, Action<Socket>? trackOutbound = null)
{
    private readonly IRedirectSocketIo io = socketIo ?? new WindowsRedirectSocketIo();

    // Ownership transfers immediately, including when disabled or metadata validation fails.
    public Task RelayAcceptedAsync(Socket accepted, CancellationToken sessionLifetime)
        => RelayCoreAsync(accepted, sessionLifetime, () => WfpSnapshot(WfpRedirectMetadata.Read(accepted, settings.Revision, io)));
    internal Task RelayAcceptedAsync(Socket accepted, CancellationToken sessionLifetime, WfpRedirectMetadata metadata, Action<bool>? handshake = null)
        => RelayCoreAsync(accepted, sessionLifetime, () => WfpSnapshot(metadata), handshake);
    internal Task RelayAttributedAsync(Socket accepted, CancellationToken sessionLifetime, RedirectedDestination destination, Action<bool>? handshake = null)
        => RelayCoreAsync(accepted, sessionLifetime, () => (destination, null), handshake);
    private static (RedirectedDestination Context, WfpRedirectRecords? Records) WfpSnapshot(WfpRedirectMetadata metadata)
        => (metadata.Context, metadata.Records ?? throw new InvalidDataException("Missing WFP redirect records."));
    internal static RedirectedDestination SnapshotAttributedDestination(RedirectedDestination context, ulong revision)
    {
        if (context is null ||
            revision == 0 || context.Revision != revision || context.AttributionProcessId == 0 ||
            context.Destination is not { } target || target.AddressFamily != AddressFamily.InterNetwork ||
            target.Port is < 1 or > 65535)
            throw new InvalidDataException("Invalid attributed destination.");
        byte[] bytes = target.Address.GetAddressBytes();
        if (bytes[0] == 0 || bytes[0] >= 224 || IPAddress.IsLoopback(target.Address))
            throw new InvalidDataException("Invalid or exempt attributed destination.");
        return context with
        {
            Destination = new IPEndPoint(new IPAddress(bytes), target.Port)
        };
    }
    private async Task RelayCoreAsync(
        Socket accepted,
        CancellationToken sessionLifetime,
        Func<(RedirectedDestination Context, WfpRedirectRecords? Records)> readMetadata,
        Action<bool>? handshake = null)
    {
        void Report(bool success)
        {
            try
            {
                handshake?.Invoke(success);
            }
            catch { }
        }
        using (accepted)
        {
            if (!settings.ExplicitlyEnabled)
                throw new InvalidOperationException("Experimental relay is disabled.");
            if (settings.Revision == 0 || !sessionLifetime.CanBeCanceled || settings.Upstream is not { SecretId: null } proxy ||
                (settings.DailyEndpoint is { } endpoint ? !settings.ResolveDailyEndpoint || ProxyCredentialProtection.Endpoint(endpoint) != proxy :
                    proxy.Kind is not (ProxyKind.Socks5 or ProxyKind.HttpConnect)) ||
                DailyRoutingValidation.NormalizeUpstreamAddress(proxy.Host) is null ||
                (!settings.ResolveDailyEndpoint && !IPAddress.TryParse(proxy.Host, out _)) || proxy.Port is < 1 or > 65535)
                throw new NotSupportedException("Relay requires a valid proxy endpoint and a cancellable revision snapshot.");
            sessionLifetime.ThrowIfCancellationRequested();
            var metadata = readMetadata();
            var destination = SnapshotAttributedDestination(metadata.Context, settings.Revision);
            sessionLifetime.ThrowIfCancellationRequested();
            UpstreamTunnel connected;
            try
            {
                connected = settings.DailyEndpoint is { } daily
                ? await UpstreamConnector.ConnectDailyAsync(
                    daily, destination.Destination.Address.ToString(), destination.Destination.Port,
                    settings.HandshakeTimeout, sessionLifetime, trackOutbound, metadata.Records, io)
                : metadata.Records is { } records
                ? await UpstreamConnector.ConnectRedirectedAsync(
                    proxy, destination.Destination, records, io, settings.HandshakeTimeout, sessionLifetime,
                    trackOutbound, settings.ResolveDailyEndpoint)
                : await UpstreamConnector.ConnectDailyAsync(
                    proxy, destination.Destination.Address.ToString(), destination.Destination.Port,
                    settings.HandshakeTimeout, sessionLifetime, trackOutbound);
            }
            catch
            {
                if (!sessionLifetime.IsCancellationRequested)
                    Report(false);
                throw;
            }
            await using var tunnel = connected;
            using var incoming = new NetworkStream(accepted, ownsSocket: false);
            using var pumps = CancellationTokenSource.CreateLinkedTokenSource(sessionLifetime);
            Report(true);
            Task upload = PumpAsync(incoming, tunnel.Stream, tunnel.CompleteWritesAsync, pumps.Token);
            Task download = PumpAsync(tunnel.Stream, incoming, _ =>
            {
                accepted.Shutdown(SocketShutdown.Send);
                return Task.CompletedTask;
            }, pumps.Token);
            try
            {
                Task first = await Task.WhenAny(upload, download);
                await first;
                // An orderly half-close must not truncate the reverse-direction response.
                await Task.WhenAll(upload, download);
            }
            catch
            {
                pumps.Cancel();
                accepted.Dispose();
                await tunnel.DisposeAsync();
                try
                {
                    await Task.WhenAll(upload, download);
                }
                catch (Exception) { /* observe both; retain original failure */ }
                throw;
            }
        }
    }

    private static async Task PumpAsync(Stream source, Stream destination, Func<CancellationToken, Task> endOfInput, CancellationToken token)
    {
        byte[] buffer = new byte[32768];
        while (true)
        {
            int count = await source.ReadAsync(buffer, token);
            if (count == 0)
            {
                token.ThrowIfCancellationRequested();
                await endOfInput(token);
                return;
            }
            await destination.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }
}
