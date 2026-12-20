using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppRoute.Contracts;

// Separate v3 wire shapes; v2 ExperimentalProtocol remains unchanged.
public static class DailyRoutingProtocol
{
    public const int Major = 3, Minor = 0, SchemaVersion = 3, MaxRules = 32, MaxUpstreams = 32, MaxConnectionResults = 100;
    public const string PipePrefix = "AppRoute.Experimental.v3.";
    public const string ProtectLogin = "protect_login";
    public const string GetState = "get_state", Save = "save", Apply = "apply", Start = "start", Stop = "stop", TestUpstream = "test_upstream", GetConnections = "get_connections", ClearConnections = "clear_connections";
    public static JsonSerializerOptions CreateJsonOptions()
    {
        var options = ExperimentalProtocol.CreateJsonOptions();
        options.Converters.Add(new StrictExperimentalEnumConverter<DailyApplyPhase>());
        options.Converters.Add(new StrictExperimentalEnumConverter<DailyTestOutcome>());
        options.Converters.Add(new StrictExperimentalEnumConverter<DailyConnectionOutcome>());
        options.Converters.Add(new StrictExperimentalEnumConverter<DailyConnectionAvailability>());
        return options;
    }
    public static T Parse<T>(ReadOnlySpan<byte> utf8)
    {
        var element = ExperimentalProtocol.Parse<JsonElement>(utf8); // applies size, depth and duplicate checks
        return element.Deserialize<T>(CreateJsonOptions()) ?? throw new JsonException("Null document.");
    }
}
public sealed record DailyUpstream
{
    public required Guid Id
    {
        get; init;
    }
    public required string Name
    {
        get; init;
    }
    public required ExperimentalProxyKind Kind
    {
        get; init;
    }
    // Retain the v3 field name for saved profiles; it also holds DNS hostnames.
    public required string Ipv4
    {
        get; init;
    }
    public required int Port
    {
        get; init;
    }
    // Only a DPAPI envelope bound to this proxy endpoint. Preserve the v3 bytes for unauthenticated profiles.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProtectedLogin
    {
        get; init;
    }
}
// Used only by the owner-authenticated, non-persistent protection request.
public sealed record DailyProtectLoginPayload(Guid Id, ExperimentalProxyKind Kind, string Address, int Port, string Username, string Password)
{
    public override string ToString() => "Proxy login [redacted]";
}
public sealed record DailyProtectedLogin(string Blob);
public sealed record DailyRule
{
    public required Guid Id
    {
        get; init;
    }
    public required string Executable
    {
        get; init;
    }
    public required bool Enabled
    {
        get; init;
    }
    public required ExperimentalAction Action
    {
        get; init;
    }
    public required Guid? UpstreamId
    {
        get; init;
    }
    // A managed assistant has a real exact-path rule. Existing user rules omit
    // this property so their serialized configuration and receipts are unchanged.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? FollowRuleId
    {
        get; init;
    }
}
public sealed record DailyHelperExclusion(Guid ParentId, string RelativePath);
public sealed record DailyConfiguration
{
    public required int SchemaVersion
    {
        get; init;
    }
    public required IReadOnlyList<DailyUpstream> Upstreams
    {
        get; init;
    }
    public required IReadOnlyList<DailyRule> Rules
    {
        get; init;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DailyHelperExclusion>? ExcludedHelpers
    {
        get; init;
    }
    public required ExperimentalAcknowledgments Acknowledge
    {
        get; init;
    }
}
// One user Apply saves this exact draft and requests its publication in the same operation.
public sealed record DailyApplyPayload
{
    public required Guid RunId
    {
        get; init;
    }
    public required long ExpectedSavedRevision
    {
        get; init;
    }
    public required long ExpectedActiveSavedRevision
    {
        get; init;
    }
    public required Guid ExpectedPublicationId
    {
        get; init;
    }
    public required DailyConfiguration Configuration
    {
        get; init;
    }
}
public sealed record DailyGetStatePayload;
public sealed record DailySavePayload(long ExpectedSavedRevision, DailyConfiguration Configuration);
public sealed record DailyApplyAccepted(Guid OperationId, Guid RunId, long SavedRevision);
public enum DailyApplyPhase
{
    None, Applying, Confirmed, Rejected, Unknown
}
public sealed record DailyRoutingState
{
    public required ExperimentalRunState State
    {
        get; init;
    }
    public required long SavedRevision
    {
        get; init;
    }
    public DailyConfiguration? SavedConfiguration
    {
        get; init;
    }
    public Guid? RunId
    {
        get; init;
    }
    public long? ActiveSavedRevision
    {
        get; init;
    }
    public long? NativeRevision
    {
        get; init;
    }
    public Guid? ActivePublicationId
    {
        get; init;
    }
    public DailyConfiguration? ActiveConfiguration
    {
        get; init;
    }
    public required DailyApplyPhase ApplyPhase
    {
        get; init;
    }
    public Guid? ApplyOperationId
    {
        get; init;
    }
    public string? ReasonCode
    {
        get; init;
    }
}
public static class DailyRoutingValidation
{
    public static IReadOnlyList<ExperimentalError> ValidateRequest(ExperimentalRequest? request)
    {
        var errors = new List<ExperimentalError>();
        void Bad(string field, string code = ExperimentalProtocol.InvalidRequest) => errors.Add(new(code, "Invalid daily request.", false, field));
        if (request is null)
        {
            Bad("request");
            return errors;
        }
        if (request.Version is null || request.Version.Major != DailyRoutingProtocol.Major || request.Version.Minor != DailyRoutingProtocol.Minor)
            Bad("version", ExperimentalProtocol.UnsupportedVersion);
        if (request.RequestId == Guid.Empty)
            Bad("requestId");
        if (request.Payload.ValueKind != JsonValueKind.Object)
        {
            Bad("payload");
            return errors;
        }
        try
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(request.Payload.GetRawText());
            switch (request.Operation)
            {
                case DailyRoutingProtocol.GetState:
                    DailyRoutingProtocol.Parse<DailyGetStatePayload>(bytes);
                    break;
                case DailyRoutingProtocol.ProtectLogin:
                    if (!ValidLogin(DailyRoutingProtocol.Parse<DailyProtectLoginPayload>(bytes)))
                        Bad("login");
                    break;
                case DailyRoutingProtocol.Save:
                    var save = DailyRoutingProtocol.Parse<DailySavePayload>(bytes);
                    if (save.ExpectedSavedRevision < 0)
                        Bad("payload.expectedSavedRevision");
                    errors.AddRange(Validate(save.Configuration));
                    break;
                case DailyRoutingProtocol.Start:
                    var start = DailyRoutingProtocol.Parse<ExperimentalStartPayload>(bytes);
                    if (start.ExpectedSavedRevision <= 0)
                        Bad("payload.expectedSavedRevision");
                    if (!ExperimentalProtocol.IsValidDurationSeconds(start.DurationSeconds))
                        Bad("payload.durationSeconds");
                    break;
                case DailyRoutingProtocol.Stop:
                    if (DailyRoutingProtocol.Parse<ExperimentalStopPayload>(bytes).RunId == Guid.Empty)
                        Bad("payload.runId");
                    break;
                case DailyRoutingProtocol.Apply:
                    errors.AddRange(Validate(DailyRoutingProtocol.Parse<DailyApplyPayload>(bytes)));
                    break;
                case DailyRoutingProtocol.TestUpstream:
                    var test = DailyRoutingProtocol.Parse<DailyTestUpstreamPayload>(bytes);
                    if (test.UpstreamId == Guid.Empty || test.ExpectedSavedRevision < 1)
                        Bad("payload");
                    break;
                case DailyRoutingProtocol.GetConnections:
                    var query = DailyRoutingProtocol.Parse<DailyGetConnectionsPayload>(bytes);
                    if (query.Limit is < 1 or > DailyRoutingProtocol.MaxConnectionResults || query.UpstreamId == Guid.Empty || query.RuleId == Guid.Empty)
                        Bad("payload");
                    break;
                case DailyRoutingProtocol.ClearConnections:
                    var clear = DailyRoutingProtocol.Parse<DailyClearConnectionsPayload>(bytes);
                    if (clear.Epoch == Guid.Empty || clear.ThroughSequence < 0)
                        Bad("payload");
                    break;
                default:
                    Bad("operation");
                    break;
            }
        }
        catch (JsonException)
        {
            Bad("payload");
        }
        return errors;
    }
    public static IReadOnlyList<ExperimentalError> ValidateResponse(ExperimentalResponse? response, Guid expectedRequestId)
    {
        var errors = new List<ExperimentalError>();
        void Bad(string field) => errors.Add(new(ExperimentalProtocol.InvalidRequest, "Invalid daily response.", false, field));
        if (response is null)
        {
            Bad("response");
            return errors;
        }
        if (response.Version is null || response.Version.Major != DailyRoutingProtocol.Major || response.Version.Minor != DailyRoutingProtocol.Minor)
            Bad("version");
        if (expectedRequestId == Guid.Empty || response.RequestId != expectedRequestId)
            Bad("requestId");
        if (response.Success)
        {
            if (response.Error is not null || response.Payload is not { ValueKind: JsonValueKind.Object })
                Bad("payload");
        }
        else if (response.Payload is not null ||
            response.Error is null || string.IsNullOrWhiteSpace(response.Error.Code) || string.IsNullOrWhiteSpace(response.Error.Message))
            Bad("error");
        return errors;
    }
    public static bool IsValidSaveResult(ExperimentalSaveResult? result) => result is { SavedRevision: > 0 };
    public static bool IsValidAccepted(ExperimentalAccepted? result) => result is not null && result.RunId != Guid.Empty;
    public static bool IsValidApplyAccepted(DailyApplyAccepted? result) => result is not null &&
        result.OperationId != Guid.Empty && result.RunId != Guid.Empty && result.SavedRevision > 0;
    public static bool IsValidTestResult(DailyTestUpstreamResult? r) => r is not null &&
        r.UpstreamId != Guid.Empty && r.SavedRevision > 0 && Enum.IsDefined(r.Kind) &&
        NormalizeUpstreamAddress(r.Ipv4) is not null && r.Port is >= 1 and <= 65535 &&
        r.TestedAt != default && Enum.IsDefined(r.Outcome) &&
        (r.ReasonCode is null ||
        r.ReasonCode.Length is > 0 and <= 128 && !r.ReasonCode.Any(char.IsControl));

    public static bool ValidLogin(DailyProtectLoginPayload login)
    {
        static bool ValidField(string? value) => value is { Length: > 0 and <= 255 } && !value.Any(char.IsControl)
            && System.Text.Encoding.UTF8.GetByteCount(value) <= 255;
        return login.Id != Guid.Empty && Enum.IsDefined(login.Kind) && NormalizeUpstreamAddress(login.Address) is not null
            && login.Port is >= 1 and <= 65535 && ValidField(login.Username) && !string.IsNullOrWhiteSpace(login.Username)
            && ValidField(login.Password) && (login.Kind == ExperimentalProxyKind.Socks5 || !login.Username.Contains(':'));
    }
    public static bool ValidEnvelope(string? blob) => blob is { Length: >= 64 and <= 2048 } && blob.StartsWith("dp1.", StringComparison.Ordinal)
        && Convert.TryFromBase64Chars(blob.AsSpan(4), stackalloc byte[1536], out int n) && n >= 32;

    // A plain hostname (including IDN) or a canonical IPv4 address, without scheme or port.
    public static string? NormalizeUpstreamAddress(string? address)
    {
        if (string.IsNullOrEmpty(address) || address.Length > 254 || address != address.Trim())
            return null;
        if (IPAddress.TryParse(address, out var literal))
            return IsUsableUpstreamIpv4(literal) && literal.ToString() == address ? address : null;
        string ascii;
        try
        {
            ascii = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(address);
        }
        catch (ArgumentException)
        {
            return null;
        }
        string labels = ascii.EndsWith('.') ? ascii[..^1] : ascii;
        if (labels.Length is 0 or > 253 || labels.All(c => char.IsAsciiDigit(c) || c == '.'))
            return null;
        return labels.Split('.').All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) ? ascii : null;
    }

    public static bool IsUsableUpstreamIpv4(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] is > 0 and < 224;
    public static bool IsCurrentTestResult(DailyTestUpstreamResult? r, DailyUpstream? p, long savedRevision) => IsValidTestResult(r) &&
        p is not null && r!.UpstreamId == p.Id && r.SavedRevision == savedRevision && r.Kind == p.Kind &&
        r.Ipv4 == p.Ipv4 && r.Port == p.Port;
    public static bool IsValidConnectionsResult(DailyConnectionsResult? r)
    {
        if (r is null ||
            !Enum.IsDefined(r.Availability) || r.Epoch == Guid.Empty || r.ThroughSequence < 0 ||
            r.Connections is null ||
            r.Connections.Count > DailyRoutingProtocol.MaxConnectionResults ||
            r.Availability == DailyConnectionAvailability.Unavailable && r.Connections.Count != 0)
            return false;
        var seen = new HashSet<long>();
        if (r.Connections.Any(c => c is not null && (c.ValidThroughRevision is <= 0 ||
            c.UpstreamName is { } name && (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl)))))
            return false;
        return r.Connections.All(c => c is not null &&
            c.Sequence > 0 && c.Sequence <= r.ThroughSequence && seen.Add(c.Sequence) && c.ObservedAt != default &&
            c.RunId != Guid.Empty && c.RuleId != Guid.Empty && c.UpstreamId != Guid.Empty &&
            !string.IsNullOrWhiteSpace(c.Executable) && c.Executable.Length <= 1024 && !c.Executable.Any(char.IsControl) &&
            c.Action == ExperimentalAction.Proxy && Enum.IsDefined(c.Outcome) &&
            (c.ReasonCode is null ||
            c.ReasonCode.Length is > 0 and <= 128 && !c.ReasonCode.Any(char.IsControl)));
    }
    public static IReadOnlyList<ExperimentalError> ValidateState(DailyRoutingState? s)
    {
        var errors = new List<ExperimentalError>();
        void Bad(string field) => errors.Add(new(ExperimentalProtocol.InvalidRequest, "Invalid daily state.", false, field));
        if (s is null)
        {
            Bad("state");
            return errors;
        }
        bool active = s.ActiveConfiguration is not null || s.ActivePublicationId is not null || s.ActiveSavedRevision is not null || s.NativeRevision is not null;
        if (!Enum.IsDefined(s.State) || !Enum.IsDefined(s.ApplyPhase))
            Bad("state");
        if (s.SavedRevision < 0 ||
            (s.SavedRevision == 0) != (s.SavedConfiguration is null) ||
            s.SavedConfiguration is not null && Validate(s.SavedConfiguration).Count != 0)
            Bad("savedConfiguration");
        if (s.RunId == Guid.Empty || s.ActivePublicationId == Guid.Empty || s.ApplyOperationId == Guid.Empty || s.ReasonCode?.Length > 128)
            Bad("identity");
        if (active &&
            (s.RunId is null ||
            s.ActiveConfiguration is null || s.ActivePublicationId is null || s.ActiveSavedRevision is null or < 1 ||
            s.ActiveSavedRevision > s.SavedRevision || s.NativeRevision is null or < 1 ||
            s.ActiveConfiguration is not null &&
            Validate(s.ActiveConfiguration).Count != 0))
            Bad("active");
        if (s.State == ExperimentalRunState.Running && !active ||
            (s.State is ExperimentalRunState.Idle or ExperimentalRunState.Stopped or ExperimentalRunState.Unavailable or ExperimentalRunState.Unknown) &&
            active)
            Bad("active");
        if ((s.ApplyPhase == DailyApplyPhase.None) != (s.ApplyOperationId is null))
            Bad("applyOperationId");
        if ((s.ApplyPhase is DailyApplyPhase.Confirmed or DailyApplyPhase.Rejected) &&
            (!active ||
            s.State != ExperimentalRunState.Running) || s.ApplyPhase == DailyApplyPhase.Unknown && active ||
            s.ApplyPhase == DailyApplyPhase.Applying && s.State != ExperimentalRunState.Unknown)
            Bad("applyPhase");
        if (s.State == ExperimentalRunState.Starting && s.RunId is null)
            Bad("runId");
        return errors;
    }
    public static IReadOnlyList<ExperimentalError> Validate(DailyConfiguration? c)
    {
        var errors = new List<ExperimentalError>();
        void Bad(string f) => errors.Add(new(ExperimentalProtocol.InvalidRequest, "Invalid daily configuration.", false, f));
        if (c is null)
        {
            Bad("configuration");
            return errors;
        }
        if (c.SchemaVersion != DailyRoutingProtocol.SchemaVersion)
            Bad("schemaVersion");
        var ids = new HashSet<Guid>();
        if (c.Upstreams is null || c.Upstreams.Count > DailyRoutingProtocol.MaxUpstreams)
            Bad("upstreams");
        else
            foreach (var p in c.Upstreams)
            {
                if (p is null)
                {
                    Bad("upstreams");
                    continue;
                }
                if (p.Id == Guid.Empty || !ids.Add(p.Id) || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 128 || p.Name.Any(char.IsControl) || !Enum.IsDefined(p.Kind) || NormalizeUpstreamAddress(p.Ipv4) is null || p.Port is < 1 or > 65535 ||
                    p.ProtectedLogin is not null && !ValidEnvelope(p.ProtectedLogin))
                    Bad("upstreams");
            }
        var rules = new HashSet<Guid>();
        if (c.Rules is null || c.Rules.Count > DailyRoutingProtocol.MaxRules)
            Bad("rules");
        else
            foreach (var r in c.Rules)
            {
                if (r is null)
                {
                    Bad("rules");
                    continue;
                }
                if (r.Id == Guid.Empty ||
                    !rules.Add(r.Id) || string.IsNullOrWhiteSpace(r.Executable) || r.Executable.Length > 1024 ||
                    r.Executable.Any(char.IsControl) || !Enum.IsDefined(r.Action))
                    Bad("rules");
                if (r.Action == ExperimentalAction.Proxy ? r.UpstreamId is null || !ids.Contains(r.UpstreamId.Value) : r.UpstreamId is not null)
                    Bad("rules.upstreamId");
                if (r.FollowRuleId is Guid parent && !c.Rules.Any(p => p is not null && p.Id == parent && p.FollowRuleId == null &&
                    p.Enabled == r.Enabled && p.Action == r.Action && p.UpstreamId == r.UpstreamId &&
                    !string.Equals(p.Executable, r.Executable, StringComparison.OrdinalIgnoreCase)))
                    Bad("rules.followRuleId");
            }
        if (c.ExcludedHelpers is { } exclusions && (exclusions.Count > 128 || exclusions.Any(x => x is null ||
            !rules.Contains(x.ParentId) || string.IsNullOrEmpty(x.RelativePath) || x.RelativePath.Length > 1024 ||
            x.RelativePath.Any(char.IsControl) || x.RelativePath.Contains(':'))))
            Bad("excludedHelpers");
        if (c.Acknowledge is not { UnmatchedDirect: true, LoopbackExempt: true, MatchedNonTcpBlocked: true, ProxyIpv6Blocked: true, PrivateBypassNotImplemented: true })
            Bad("acknowledge");
        return errors;
    }
    public static IReadOnlyList<ExperimentalError> Validate(DailyApplyPayload? p)
    {
        var errors = new List<ExperimentalError>();
        if (p is null)
        {
            errors.Add(new(ExperimentalProtocol.InvalidRequest, "Missing apply request.", false, "payload"));
            return errors;
        }
        if (p.RunId == Guid.Empty ||
            p.ExpectedPublicationId == Guid.Empty || p.ExpectedSavedRevision < 1 || p.ExpectedActiveSavedRevision < 1 ||
            p.ExpectedActiveSavedRevision > p.ExpectedSavedRevision)
            errors.Add(new(ExperimentalProtocol.InvalidRequest, "Invalid apply identity or revision.", false, "payload"));
        errors.AddRange(Validate(p.Configuration));
        return errors;
    }
}




