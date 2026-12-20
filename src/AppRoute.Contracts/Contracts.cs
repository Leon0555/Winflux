using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppRoute.Contracts;

// Wire values are named strings. Unknown values must be rejected, not interpreted as defaults.
public enum ProxyKind
{
    Socks5, HttpConnect, HttpsConnect
}
public enum RuleAction
{
    Proxy, Direct, Block
}
public enum Transport
{
    Tcp, Udp
}
public enum BackendState
{
    Unavailable, Simulated, Inactive, Starting, Active, Degraded, Stopping, Faulted
}
public enum LockState
{
    Unavailable, Disabled, Pending, Armed, Degraded
}
public enum MatchKind
{
    Executable, Directory, PackageIdentity
}

public sealed record Proxy
{
    public required Guid Id
    {
        get; init;
    }
    public required string Name
    {
        get; init;
    }
    public required ProxyKind Kind
    {
        get; init;
    }
    public required string Host
    {
        get; init;
    }
    public required int Port
    {
        get; init;
    }
    // Reference to a separately protected secret; never the credential itself.
    public string? SecretId
    {
        get; init;
    }
}

public sealed record Rule
{
    public required Guid Id
    {
        get; init;
    }
    public required string Name
    {
        get; init;
    }
    public bool Enabled { get; init; } = true;
    public required MatchKind MatchKind
    {
        get; init;
    }
    public required string MatchValue
    {
        get; init;
    }
    public bool IncludeChildren
    {
        get; init;
    }
    public required RuleAction Action
    {
        get; init;
    }
    public Guid? ProxyId
    {
        get; init;
    }
    public bool NetworkLock
    {
        get; init;
    }
    public bool AllowDirectOnProxyFailure
    {
        get; init;
    }
    public IReadOnlyList<string> Hosts { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> IpOrCidrs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<PortRange> Ports { get; init; } = Array.Empty<PortRange>();
    public IReadOnlyList<string> Exclusions { get; init; } = Array.Empty<string>();
}
public sealed record PortRange(int First, int Last);
public sealed record Profile
{
    public required Guid Id
    {
        get; init;
    }
    public required string Name
    {
        get; init;
    }
    public bool BypassPrivateNetworks { get; init; } = true;
    public IReadOnlyList<Proxy> Proxies { get; init; } = Array.Empty<Proxy>();
    // Order is significant: first enabled match wins; unmatched is Direct.
    public IReadOnlyList<Rule> Rules { get; init; } = Array.Empty<Rule>();
}
public sealed record EngineStatus
{
    public required BackendState Backend
    {
        get; init;
    }
    public required LockState NetworkLock
    {
        get; init;
    }
    public required long ActiveRevision
    {
        get; init;
    }
    public string? ReasonCode
    {
        get; init;
    }
}
public sealed record ProcessIdentity(uint ProcessId, long CreationTimeUtcTicks, string OwnerSid);
public sealed record ConnectionEvent
{
    public required Guid ConnectionId
    {
        get; init;
    }
    public required DateTimeOffset Timestamp
    {
        get; init;
    }
    public required ProcessIdentity Process
    {
        get; init;
    }
    public required Transport Transport
    {
        get; init;
    }
    public required string DestinationAddress
    {
        get; init;
    }
    public required int DestinationPort
    {
        get; init;
    }
    public string? DestinationHost
    {
        get; init;
    }
    public Guid? RuleId
    {
        get; init;
    }
    public required RuleAction Action
    {
        get; init;
    }
    public required string MatchReason
    {
        get; init;
    }
    public required long ConfigRevision
    {
        get; init;
    }
}
public sealed record TrafficAggregate
{
    public required DateTimeOffset WindowStart
    {
        get; init;
    }
    public required DateTimeOffset WindowEnd
    {
        get; init;
    }
    public Guid? RuleId
    {
        get; init;
    }
    public required long BytesSent
    {
        get; init;
    }
    public required long BytesReceived
    {
        get; init;
    }
}

public sealed record ProtocolVersion(int Major, int Minor);
public sealed record ServiceRequest
{
    public required ProtocolVersion Version
    {
        get; init;
    }
    public required Guid RequestId
    {
        get; init;
    }
    public required string Operation
    {
        get; init;
    }
    // Required for configuration mutations; optimistic concurrency against active revision.
    public long? ExpectedRevision
    {
        get; init;
    }
    public JsonElement Payload
    {
        get; init;
    }
}
public sealed record ServiceResponse
{
    public required ProtocolVersion Version
    {
        get; init;
    }
    public required Guid RequestId
    {
        get; init;
    }
    public required long ActiveRevision
    {
        get; init;
    }
    public required bool Success
    {
        get; init;
    }
    public JsonElement? Payload
    {
        get; init;
    }
    public ProtocolError? Error
    {
        get; init;
    }
}
public sealed record ProtocolError(string Code, string Message, bool Retryable, string? Field = null);

public static class WireJson
{
    // Callers must validate deserialized values and enforce frame limits before parsing.
    public static JsonSerializerOptions CreateOptions() => new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 32,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
}

public static class ContractValidation
{
    public static IReadOnlyList<ProtocolError> Validate(Profile? profile)
    {
        var errors = new List<ProtocolError>();
        void Invalid(string field, string code) => errors.Add(new ProtocolError(code, "Invalid configuration value.", false, field));
        if (profile is null)
        {
            Invalid("profile", "required");
            return errors;
        }
        if (profile.Id == Guid.Empty || string.IsNullOrWhiteSpace(profile.Name))
            Invalid("profile", "invalid_identity");
        var proxyIds = new HashSet<Guid>();
        if (profile.Proxies is null)
            Invalid("proxies", "required");
        else
            foreach (var proxy in profile.Proxies)
            {
                if (proxy is null)
                {
                    Invalid("proxies", "null_item");
                    continue;
                }
                if (proxy.Id == Guid.Empty ||
                    !proxyIds.Add(proxy.Id) || string.IsNullOrWhiteSpace(proxy.Name) || string.IsNullOrWhiteSpace(proxy.Host) ||
                    proxy.Port is < 1 or > 65535 || !Enum.IsDefined(proxy.Kind))
                    Invalid("proxies", "invalid_proxy");
                if (proxy.SecretId is not null && string.IsNullOrWhiteSpace(proxy.SecretId))
                    Invalid("proxies.secretId", "invalid_secret_id");
            }
        var ruleIds = new HashSet<Guid>();
        if (profile.Rules is null)
            Invalid("rules", "required");
        else
            foreach (var rule in profile.Rules)
            {
                if (rule is null)
                {
                    Invalid("rules", "null_item");
                    continue;
                }
                if (rule.Id == Guid.Empty ||
                    !ruleIds.Add(rule.Id) || string.IsNullOrWhiteSpace(rule.Name) || string.IsNullOrWhiteSpace(rule.MatchValue) ||
                    !Enum.IsDefined(rule.MatchKind) || !Enum.IsDefined(rule.Action))
                    Invalid("rules", "invalid_rule");
                if (rule.Action == RuleAction.Proxy && (rule.ProxyId is null || !proxyIds.Contains(rule.ProxyId.Value)))
                    Invalid("rules.proxyId", "invalid_reference");
                if (rule.Action != RuleAction.Proxy && rule.ProxyId is not null)
                    Invalid("rules.proxyId", "unexpected_reference");
                if (rule.Action == RuleAction.Direct && (rule.NetworkLock || rule.AllowDirectOnProxyFailure))
                    Invalid("rules.action", "direct_policy_conflict");
                if (rule.NetworkLock && rule.AllowDirectOnProxyFailure)
                    Invalid("rules", "lock_fallback_conflict");
                if (rule.Ports is null)
                    Invalid("rules.ports", "required");
                else if (rule.Ports.Any(p => p is null || p.First < 1 || p.Last > 65535 || p.First > p.Last))
                    Invalid("rules.ports", "invalid_port_range");
                ValidateStrings(rule.Hosts, "rules.hosts");
                ValidateStrings(rule.IpOrCidrs, "rules.ipOrCidrs");
                ValidateStrings(rule.Exclusions, "rules.exclusions");
            }
        return errors;
        void ValidateStrings(IReadOnlyList<string>? values, string field)
        {
            if (values is null)
                Invalid(field, "required");
            else if (values.Any(string.IsNullOrWhiteSpace))
                Invalid(field, "invalid_item");
        }
    }
}
