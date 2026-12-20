using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

public sealed record ExperimentalHostAcknowledgments
{
    public required bool UnmatchedDirect
    {
        get; init;
    }
    public required bool LoopbackExempt
    {
        get; init;
    }
    public required bool MatchedNonTcpBlocked
    {
        get; init;
    }
    public required bool ProxyIpv6Blocked
    {
        get; init;
    }
    public required bool PrivateBypassNotImplemented
    {
        get; init;
    }
}
public sealed record ExperimentalHostProxy
{
    public required string Ipv4
    {
        get; init;
    }
    public required int Port
    {
        get; init;
    }
}
public sealed record ExperimentalHostRule
{
    public required string Executable
    {
        get; init;
    }
    public required DriverRuleAction Action
    {
        get; init;
    }
}
public sealed record ExperimentalHostConfiguration
{
    public required int SchemaVersion
    {
        get; init;
    }
    public required bool Enabled
    {
        get; init;
    }
    public required string OwnerSid
    {
        get; init;
    }
    public required ExperimentalHostProxy Proxy
    {
        get; init;
    }
    public required IReadOnlyList<ExperimentalHostRule> Rules
    {
        get; init;
    }
    public required ExperimentalHostAcknowledgments Acknowledge
    {
        get; init;
    }

    public static ExperimentalHostConfiguration Parse(byte[] bytes)
    {
        if (bytes.Length is 0 or > WireProtocol.MaximumFrame)
            throw new InvalidDataException("Experimental configuration exceeds bound.");
        string json = new UTF8Encoding(false, true).GetString(bytes);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        WireProtocol.RejectDuplicates(document.RootElement);
        var config = document.RootElement.Deserialize<ExperimentalHostConfiguration>(WireProtocol.Json) ?? throw new JsonException();
        config.Validate();
        return config;
    }

    public void Validate()
    {
        if (SchemaVersion != 1 ||
            !Enabled ||
            Acknowledge is not { UnmatchedDirect: true, LoopbackExempt: true, MatchedNonTcpBlocked: true, ProxyIpv6Blocked: true, PrivateBypassNotImplemented: true })
            throw new InvalidDataException("Explicit experiment enable and all limitation acknowledgments are required.");
        if (OwnerSid is null || OwnerSid.Length > 184 || new SecurityIdentifier(OwnerSid).Value != OwnerSid)
            throw new InvalidDataException("Canonical owner SID required.");
        if (Proxy is null || !IPAddress.TryParse(Proxy.Ipv4, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != Proxy.Ipv4 || ip.GetAddressBytes()[0] is 0 or >= 224 || Proxy.Port is < 1 or > 65535)
            throw new InvalidDataException("Explicit unicast IPv4 SOCKS5 endpoint required.");
        if (Rules is null ||
            Rules.Count is 0 or > 32 ||
            Rules.Any(r => r is null ||
            !Enum.IsDefined(r.Action) || string.IsNullOrWhiteSpace(r.Executable) ||
            r.Executable.Length > 1024))
            throw new InvalidDataException("One to 32 exact executable rules required.");
    }

    public ExperimentalHostPlan Prepare(Func<string, DriverApplicationId>? resolve = null)
    {
        Validate();
        resolve ??= WindowsDriverApplicationIds.Resolve;
        var sid = new SecurityIdentifier(OwnerSid);
        byte[] binary = new byte[sid.BinaryLength];
        sid.GetBinaryForm(binary, 0);
        return new(binary, Rules.Select(r => new ExperimentalDriverRule(r.Action, resolve(r.Executable))).ToArray(),
            new Proxy { Id = Guid.NewGuid(), Name = "Experimental SOCKS5", Kind = ProxyKind.Socks5, Host = Proxy.Ipv4, Port = Proxy.Port });
    }
}
public sealed record ExperimentalHostPlan(byte[] OwnerSid, IReadOnlyList<ExperimentalDriverRule> Rules, Proxy Upstream);
