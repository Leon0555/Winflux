using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using AppRoute.Contracts;

namespace AppRoute.Service;

// Ephemeral input only. Never serialized into Profile or logged by this connector.
public sealed record ProxyCredentials(string Username, string Password)
{
    public override string ToString() => "Proxy credentials [redacted]";
}
internal sealed class ProxyLoginRejectedException() : IOException("The proxy rejected authentication.");
internal sealed class DailyProxyResolutionException() : IOException("Proxy host has no usable IPv4 address.");
public sealed class UpstreamTunnel(TcpClient client, Stream stream) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;
    // Experimental SOCKS5/plain HTTP CONNECT tunnels preserve TCP half-close.
    public void CompleteWrites()
    {
        if (Stream is SslStream)
            throw new NotSupportedException("TLS half-close is not supported by this relay.");
        client.Client.Shutdown(SocketShutdown.Send);
    }
    internal async Task CompleteWritesAsync(CancellationToken token)
    {
        // Send close_notify without closing the inbound half of the proxy tunnel.
        if (Stream is SslStream ssl)
            await ssl.ShutdownAsync().WaitAsync(token);
        else
            CompleteWrites();
    }
    public async ValueTask DisposeAsync()
    {
        try
        {
            await Stream.DisposeAsync();
        }
        finally
        {
            client.Dispose();
        }
    }
}

public static class UpstreamConnector
{
    public static async Task<UpstreamTunnel> ConnectAsync(Proxy proxy, string destinationHost, int destinationPort,
        ProxyCredentials? credentials, TimeSpan timeout, CancellationToken cancellationToken = default)
        => await ConnectCoreAsync(proxy, destinationHost, destinationPort, credentials, timeout, cancellationToken, null, null);

    internal static Task<UpstreamTunnel> ConnectDailyAsync(DailyUpstream upstream, string destinationHost, int destinationPort,
        TimeSpan timeout, CancellationToken token, Action<Socket>? trackSocket = null,
        WfpRedirectRecords? records = null, IRedirectSocketIo? io = null)
        => ConnectCoreAsync(ProxyCredentialProtection.Endpoint(upstream), destinationHost, destinationPort, ProxyCredentialProtection.Open(upstream),
            timeout, token, records, io, trackSocket, resolveDailyEndpoint: true);

    internal static Task<UpstreamTunnel> ConnectDailyAsync(Proxy proxy, string destinationHost, int destinationPort,
        TimeSpan timeout, CancellationToken token, Action<Socket>? trackSocket = null)
        => ConnectCoreAsync(proxy, destinationHost, destinationPort, null, timeout, token, null, null, trackSocket, resolveDailyEndpoint: true);

    internal static Task<UpstreamTunnel> ConnectRedirectedAsync(Proxy proxy, IPEndPoint destination,
        WfpRedirectRecords records, IRedirectSocketIo io, TimeSpan timeout, CancellationToken token,
        Action<Socket>? trackSocket = null, bool resolveDailyEndpoint = false)
    {
        if (proxy.Kind is not (ProxyKind.Socks5 or ProxyKind.HttpConnect) || proxy.SecretId is not null || destination.AddressFamily != AddressFamily.InterNetwork)
            throw new NotSupportedException("Redirected experiment supports only unauthenticated IPv4 SOCKS5/plain HTTP CONNECT.");
        return ConnectCoreAsync(proxy, destination.Address.ToString(), destination.Port, null, timeout, token, records, io, trackSocket, resolveDailyEndpoint);
    }

    private static async Task<UpstreamTunnel> ConnectCoreAsync(Proxy proxy, string destinationHost, int destinationPort,
        ProxyCredentials? credentials, TimeSpan timeout, CancellationToken cancellationToken, WfpRedirectRecords? records,
        IRedirectSocketIo? io, Action<Socket>? trackSocket = null, bool resolveDailyEndpoint = false)
    {
        string? dailyHost = resolveDailyEndpoint ? DailyRoutingValidation.NormalizeUpstreamAddress(proxy.Host) : null;
        if (!Enum.IsDefined(proxy.Kind) || !(resolveDailyEndpoint ? dailyHost is not null : ProfileValidator.Host(proxy.Host)) || proxy.Port is < 1 or > 65535 ||
            !ProfileValidator.Host(destinationHost) || destinationPort is < 1 or > 65535 || timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentException("Invalid connector endpoint or timeout.");
        if (credentials is not null &&
            (credentials.Username is null ||
            credentials.Password is null || credentials.Username.Length > 255 || credentials.Password.Length > 255))
            throw new ArgumentException("Invalid ephemeral credentials.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        if (records is not null && io is null)
            throw new ArgumentException("Redirected connector requires socket metadata I/O.");
        IPAddress[]? addresses = null;
        if (dailyHost is not null)
            addresses = await ResolveDailyIpv4Async(dailyHost, token);
        else if (records is not null)
        {
            if (!IPAddress.TryParse(proxy.Host, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("Redirected connector requires an explicit IPv4 proxy endpoint.");
            addresses = [address];
        }
        var client = addresses is null ? new TcpClient() : await ConnectIpv4Async(addresses, proxy.Port, records, io, trackSocket, token);
        Stream? stream = null;
        try
        {
            if (addresses is null)
                await client.ConnectAsync(proxy.Host, proxy.Port, token);
            stream = client.GetStream();
            if (proxy.Kind == ProxyKind.HttpsConnect)
            {
                var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = tls;
                // No certificate validation bypass and no custom trust store.
                await tls.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = (dailyHost ?? proxy.Host).TrimEnd('.'),
                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.Online
                    },
                    token);
            }
            if (proxy.Kind == ProxyKind.Socks5)
                await SocksAsync(stream, destinationHost, destinationPort, credentials, token);
            else
                await HttpAsync(stream, destinationHost, destinationPort, credentials, token);
            return new UpstreamTunnel(client, stream);
        }
        catch
        {
            if (stream is not null)
                await stream.DisposeAsync();
            client.Dispose();
            throw;
        }
    }

    private static async Task<IPAddress[]> ResolveDailyIpv4Async(string host, CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var literal))
            return [literal];
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, token);
        }
        catch (SocketException)
        {
            throw new DailyProxyResolutionException();
        }
        var usable = addresses.Where(DailyRoutingValidation.IsUsableUpstreamIpv4).Distinct().ToArray();
        return usable.Length > 0 ? usable : throw new DailyProxyResolutionException();
    }

    private static async Task<TcpClient> ConnectIpv4Async(IPAddress[] addresses, int port, WfpRedirectRecords? records,
        IRedirectSocketIo? io, Action<Socket>? trackSocket, CancellationToken token)
    {
        for (int i = 0; ; i++)
        {
            token.ThrowIfCancellationRequested();
            var client = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                trackSocket?.Invoke(client.Client);
                if (records is not null && (client.Client.Connected || io!.Set(client.Client, WfpRedirectMetadata.SetRecords, records.Copy()) != 0))
                    throw new InvalidDataException("Failed to propagate WFP redirect records before connect.");
                // Each IPv4 attempt owns a socket with its own redirect records.
                await client.ConnectAsync(addresses[i], port, token);
                return client;
            }
            catch (SocketException) when (i + 1 < addresses.Length)
            {
                client.Dispose();
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    private static async Task SocksAsync(Stream stream, string host, int port, ProxyCredentials? credentials, CancellationToken token)
    {
        await stream.WriteAsync(credentials is null ? new byte[] { 5, 1, 0 } : new byte[] { 5, 1, 2 }, token);
        byte[] selection = new byte[2];
        await stream.ReadExactlyAsync(selection, token);
        if (selection[0] != 5)
            throw new IOException("Invalid SOCKS5 method response.");
        if (selection[1] != (credentials is null ? 0 : 2))
            throw new ProxyLoginRejectedException();
        if (selection[1] == 2)
        {
            byte[] username = Encoding.UTF8.GetBytes(credentials!.Username), password = Encoding.UTF8.GetBytes(credentials.Password);
            if (username.Length is 0 or > 255 || password.Length is 0 or > 255)
                throw new ArgumentException("SOCKS5 credentials exceed protocol bounds.");
            byte[] auth = [1, (byte)username.Length, .. username, (byte)password.Length, .. password];
            try
            {
                await stream.WriteAsync(auth, token);
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(auth);
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(username);
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(password);
            }
            await stream.ReadExactlyAsync(selection, token);
            if (selection[0] != 1)
                throw new IOException("Invalid SOCKS5 authentication response.");
            if (selection[1] != 0)
                throw new ProxyLoginRejectedException();
        }
        byte[] address;
        if (IPAddress.TryParse(host, out var ip))
            address = [(byte)(ip.AddressFamily == AddressFamily.InterNetwork ? 1 : 4), .. ip.GetAddressBytes()];
        else
        {
            byte[] name = Encoding.ASCII.GetBytes(host);
            address = [3, (byte)name.Length, .. name];
        }
        byte[] connectRequest = [5, 1, 0, .. address, (byte)(port >> 8), (byte)port];
        await stream.WriteAsync(connectRequest, token);
        byte[] reply = new byte[4];
        await stream.ReadExactlyAsync(reply, token);
        if (reply[0] != 5 || reply[1] != 0 || reply[2] != 0)
            throw new IOException("SOCKS5 CONNECT rejected.");
        int count;
        switch (reply[3])
        {
            case 1:
                count = 4;
                break;
            case 4:
                count = 16;
                break;
            case 3:
                byte[] length = new byte[1];
                await stream.ReadExactlyAsync(length, token);
                count = length[0];
                if (count == 0)
                    throw new IOException("Invalid SOCKS5 address.");
                break;
            default:
                throw new IOException("Invalid SOCKS5 address type.");
        }
        await stream.ReadExactlyAsync(new byte[count + 2], token);
    }

    internal static async Task HttpAsync(Stream stream, string host, int port, ProxyCredentials? credentials, CancellationToken token)
    {
        string authority = IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{host}]:{port}" : $"{host}:{port}";
        var first = Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n");
        byte[] request;
        if (credentials is null)
            request = [.. first, 13, 10];
        else
        {
            if (credentials.Username.Contains(':'))
                throw new ArgumentException("Basic authentication username cannot contain colon.");
            byte[] prefix = "Proxy-Authorization: Basic "u8.ToArray();
            byte[] clear = new byte[Encoding.UTF8.GetByteCount(credentials.Username) + 1 + Encoding.UTF8.GetByteCount(credentials.Password)];
            try
            {
                int pos = Encoding.UTF8.GetBytes(credentials.Username, clear);
                clear[pos++] = (byte)':';
                Encoding.UTF8.GetBytes(credentials.Password, clear.AsSpan(pos));
                int size = System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(clear.Length);
                request = new byte[first.Length + prefix.Length + size + 4];
                first.CopyTo(request, 0);
                prefix.CopyTo(request, first.Length);
                System.Buffers.Text.Base64.EncodeToUtf8(clear, request.AsSpan(first.Length + prefix.Length, size), out _, out _);
                "\r\n\r\n"u8.CopyTo(request.AsSpan(request.Length - 4));
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(clear);
            }
        }
        try
        {
            await stream.WriteAsync(request, token);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(request);
        }
        // Single-byte reads deliberately avoid consuming tunneled data after the header boundary.
        var header = new List<byte>();
        byte[] one = new byte[1];
        while (header.Count < 16384)
        {
            await stream.ReadExactlyAsync(one, token);
            header.Add(one[0]);
            int n = header.Count;
            if (n >= 4 && header[n - 4] == 13 && header[n - 3] == 10 && header[n - 2] == 13 && header[n - 1] == 10)
            {
                if (header.Any(b => b > 126 || (b < 32 && b is not (9 or 10 or 13))))
                    throw new IOException("Invalid CONNECT response.");
                string text = Encoding.ASCII.GetString(header.ToArray());
                string[] lines = text.Split("\r\n");
                if (lines.Any(line => line.Contains('\r') || line.Contains('\n')))
                    throw new IOException("Invalid CONNECT line endings.");
                string[] status = lines[0].Split(' ', 3);
                if (status.Length >= 2 && (status[0] is "HTTP/1.1" or "HTTP/1.0") && status[1] == "407")
                    throw new ProxyLoginRejectedException();
                if (status.Length < 2 ||
                    status[0] is not ("HTTP/1.1" or "HTTP/1.0") || status[1].Length != 3 || !int.TryParse(status[1], out int code) ||
                    code is < 200 or > 299)
                    throw new IOException("HTTP CONNECT rejected.");
                foreach (string line in lines.Skip(1).Where(l => l.Length != 0))
                {
                    int colon = line.IndexOf(':');
                    if (colon <= 0 ||
                        line[..colon].Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c)) ||
                        line.Contains('\n') || line.Contains('\r'))
                        throw new IOException("Invalid CONNECT headers.");
                }
                return;
            }
        }
        throw new IOException("CONNECT response exceeded header limit.");
    }
}
