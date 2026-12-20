using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppRoute.Contracts;

public static class ExperimentalProtocol
{
    public const int Major = 2, Minor = 0, SchemaVersion = 2, MaximumFrameBytes = 1024 * 1024, MinDurationSeconds = 1, MaxDurationSeconds = 600, DefaultDurationSeconds = 120;
    public static bool IsValidDurationSeconds(int? value) => value is null || value is >= MinDurationSeconds and <= MaxDurationSeconds;
    public const string PipePrefix = "AppRoute.Experimental.v2.";
    public const string GetState = "get_state", Save = "save", Start = "start", Stop = "stop";
    public const string InvalidRequest = "invalid_request", Unauthorized = "unauthorized", UnsupportedVersion = "unsupported_version", RevisionConflict = "revision_conflict", RequestIdConflict = "request_id_conflict", Unavailable = "unavailable", OutcomeUnknown = "outcome_unknown", RunConflict = "run_conflict", InternalError = "internal_error";
    public static JsonSerializerOptions CreateJsonOptions() => new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 32,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new StrictExperimentalEnumConverter<ExperimentalProxyKind>(),
            new StrictExperimentalEnumConverter<ExperimentalAction>(),
            new StrictExperimentalEnumConverter<ExperimentalRunState>()
        }
    };

    // Strict parsing is mandatory at both pipe endpoints, before operation-specific validation.
    public static T Parse<T>(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty || utf8.Length > MaximumFrameBytes)
            throw new JsonException("Frame length invalid.");
        using var doc = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicates(doc.RootElement);
        return doc.RootElement.Deserialize<T>(CreateJsonOptions()) ?? throw new JsonException("Null document.");
    }
    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new JsonException("Duplicate property.");
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                RejectDuplicates(item);
    }
}

public sealed class StrictExperimentalEnumConverter<T> : JsonConverter<T> where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("Expected named enum.");
        var name = reader.GetString();
        foreach (var value in Enum.GetValues<T>())
            if (string.Equals(Enum.GetName(value), name, StringComparison.Ordinal))
                return value;
        throw new JsonException("Unknown or noncanonical enum.");
    }
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Enum.GetName(value) ?? throw new JsonException("Undefined enum."));
}

public enum ExperimentalProxyKind
{
    Socks5, HttpConnect, HttpsConnect
}
public enum ExperimentalAction
{
    Proxy, Direct, Block
}
public enum ExperimentalRunState
{
    Unavailable, Idle, Starting, Running, Stopping, Stopped, Faulted, Unknown
}
public sealed record ExperimentalVersion(int Major, int Minor);
public sealed record ExperimentalRequest
{
    public required ExperimentalVersion Version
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
    public required JsonElement Payload
    {
        get; init;
    }
}
public sealed record ExperimentalResponse
{
    public required ExperimentalVersion Version
    {
        get; init;
    }
    public required Guid RequestId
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
    public ExperimentalError? Error
    {
        get; init;
    }
}
public sealed record ExperimentalError(string Code, string Message, bool Retryable, string? Field = null);
public sealed record ExperimentalProxy
{
    [JsonRequired] public ExperimentalProxyKind Kind { get; init; } = ExperimentalProxyKind.Socks5;
    public required string Ipv4
    {
        get; init;
    }
    public required int Port
    {
        get; init;
    }
}
public sealed record ExperimentalRule
{
    public required string Executable
    {
        get; init;
    }
    public required ExperimentalAction Action
    {
        get; init;
    }
}
public sealed record ExperimentalAcknowledgments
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
public sealed record ExperimentalConfiguration
{
    public required int SchemaVersion
    {
        get; init;
    }
    public required ExperimentalProxy Proxy
    {
        get; init;
    }
    public required IReadOnlyList<ExperimentalRule> Rules
    {
        get; init;
    }
    public required ExperimentalAcknowledgments Acknowledge
    {
        get; init;
    }
}
public sealed record ExperimentalGetStatePayload;
public sealed record ExperimentalSavePayload
{
    public required long ExpectedSavedRevision
    {
        get; init;
    }
    public required ExperimentalConfiguration Configuration
    {
        get; init;
    }
}
public sealed record ExperimentalStartPayload
{
    public required long ExpectedSavedRevision
    {
        get; init;
    }
    public required int? DurationSeconds
    {
        get; init;
    }
}
public sealed record ExperimentalStopPayload
{
    public required Guid? RunId
    {
        get; init;
    }
}
public sealed record ExperimentalSaveResult(long SavedRevision);
public sealed record ExperimentalAccepted(Guid RunId);
public sealed record ExperimentalState
{
    public required ExperimentalRunState State
    {
        get; init;
    }
    public required long SavedRevision
    {
        get; init;
    }
    public ExperimentalConfiguration? SavedConfiguration
    {
        get; init;
    }
    public Guid? RunId
    {
        get; init;
    }
    public long? AppliedSavedRevision
    {
        get; init;
    }
    public long? ObservedNativeRevision
    {
        get; init;
    }
    public string? ReasonCode
    {
        get; init;
    }
}

public static class ExperimentalValidation
{
    public static IReadOnlyList<ExperimentalError> Validate(ExperimentalRequest? request)
    {
        var errors = new List<ExperimentalError>();
        void Error(string field, string code = ExperimentalProtocol.InvalidRequest) => errors.Add(new(code, "Invalid experimental request.", false, field));
        if (request is null)
        {
            Error("request");
            return errors;
        }
        if (request.Version is null || request.Version.Major != ExperimentalProtocol.Major || request.Version.Minor != ExperimentalProtocol.Minor)
            Error("version", ExperimentalProtocol.UnsupportedVersion);
        if (request.RequestId == Guid.Empty)
            Error("requestId");
        try
        {
            if (request.Payload.ValueKind != JsonValueKind.Object)
            {
                Error("payload");
                return errors;
            }
            var json = System.Text.Encoding.UTF8.GetBytes(request.Payload.GetRawText());
            switch (request.Operation)
            {
                case ExperimentalProtocol.GetState:
                    ExperimentalProtocol.Parse<ExperimentalGetStatePayload>(json);
                    break;
                case ExperimentalProtocol.Save:
                    var save = ExperimentalProtocol.Parse<ExperimentalSavePayload>(json);
                    if (save.ExpectedSavedRevision < 0)
                        Error("payload.expectedSavedRevision");
                    ValidateConfiguration(save.Configuration, errors);
                    break;
                case ExperimentalProtocol.Start:
                    var start = ExperimentalProtocol.Parse<ExperimentalStartPayload>(json);
                    if (start.ExpectedSavedRevision <= 0)
                        Error("payload.expectedSavedRevision");
                    if (!ExperimentalProtocol.IsValidDurationSeconds(start.DurationSeconds))
                        Error("payload.durationSeconds");
                    break;
                case ExperimentalProtocol.Stop:
                    if (ExperimentalProtocol.Parse<ExperimentalStopPayload>(json).RunId == Guid.Empty)
                        Error("payload.runId");
                    break;
                default:
                    Error("operation");
                    break;
            }
        }
        catch (JsonException)
        {
            Error("payload");
        }
        return errors;
    }
    public static IReadOnlyList<ExperimentalError> ValidateResponse(ExperimentalResponse? response, Guid expectedRequestId)
    {
        var errors = new List<ExperimentalError>();
        void Error(string field) => errors.Add(new(ExperimentalProtocol.InvalidRequest, "Invalid experimental response.", false, field));
        if (response is null)
        {
            Error("response");
            return errors;
        }
        if (response.Version is null || response.Version.Major != ExperimentalProtocol.Major || response.Version.Minor != ExperimentalProtocol.Minor)
            Error("version");
        if (expectedRequestId == Guid.Empty || response.RequestId != expectedRequestId)
            Error("requestId");
        if (response.Success)
        {
            if (response.Error is not null || response.Payload is not { ValueKind: JsonValueKind.Object })
                Error("payload");
        }
        else if (response.Payload is not null ||
            response.Error is null || string.IsNullOrWhiteSpace(response.Error.Code) || string.IsNullOrWhiteSpace(response.Error.Message))
            Error("error");
        return errors;
    }
    public static IReadOnlyList<ExperimentalError> ValidateState(ExperimentalState? state)
    {
        var errors = new List<ExperimentalError>();
        void Error(string field) => errors.Add(new(ExperimentalProtocol.InvalidRequest, "Invalid experimental state.", false, field));
        if (state is null)
        {
            Error("state");
            return errors;
        }
        if (!Enum.IsDefined(state.State))
            Error("state");
        if (state.SavedRevision < 0 || (state.SavedRevision == 0) != (state.SavedConfiguration is null))
            Error("savedRevision");
        if (state.SavedConfiguration is not null && ValidateConfiguration(state.SavedConfiguration).Count != 0)
            Error("savedConfiguration");
        if (state.RunId == Guid.Empty ||
            state.AppliedSavedRevision is <= 0 || state.ObservedNativeRevision is <= 0 || state.AppliedSavedRevision > state.SavedRevision)
            Error("run");
        if (state.RunId is null && (state.AppliedSavedRevision is not null || state.ObservedNativeRevision is not null))
            Error("runId");
        if (state.State is ExperimentalRunState.Starting or ExperimentalRunState.Stopping && (state.RunId is null || state.AppliedSavedRevision is null))
            Error("run");
        if (state.State == ExperimentalRunState.Running && (state.RunId is null || state.AppliedSavedRevision is null || state.ObservedNativeRevision is null))
            Error("run");
        if (state.State is ExperimentalRunState.Idle or ExperimentalRunState.Unavailable &&
            (state.RunId is not null ||
            state.AppliedSavedRevision is not null || state.ObservedNativeRevision is not null))
            Error("run");
        return errors;
    }
    public static IReadOnlyList<ExperimentalError> ValidateConfiguration(ExperimentalConfiguration? configuration)
    {
        var errors = new List<ExperimentalError>();
        ValidateConfiguration(configuration, errors);
        return errors;
    }
    private static void ValidateConfiguration(ExperimentalConfiguration? c, List<ExperimentalError> errors)
    {
        void Error(string field) => errors.Add(new(ExperimentalProtocol.InvalidRequest, "Invalid experimental configuration.", false, field));
        if (c is null)
        {
            Error("payload.configuration");
            return;
        }
        if (c.SchemaVersion != ExperimentalProtocol.SchemaVersion)
            Error("payload.configuration.schemaVersion");
        if (c.Proxy is null ||
            c.Proxy.Kind is not (ExperimentalProxyKind.Socks5 or ExperimentalProxyKind.HttpConnect) ||
            !IPAddress.TryParse(c.Proxy.Ipv4, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != c.Proxy.Ipv4 || ip.GetAddressBytes()[0] is 0 or >= 224 || c.Proxy.Port is < 1 or > 65535)
            Error("payload.configuration.proxy");
        if (c.Rules is null || c.Rules.Count is < 1 or > 32)
            Error("payload.configuration.rules");
        else
            foreach (var rule in c.Rules)
                if (rule is null ||
                    !Enum.IsDefined(rule.Action) || string.IsNullOrWhiteSpace(rule.Executable) || rule.Executable.Length > 1024 ||
                    rule.Executable.Any(char.IsControl))
                    Error("payload.configuration.rules");
        if (c.Acknowledge is not { UnmatchedDirect: true, LoopbackExempt: true, MatchedNonTcpBlocked: true, ProxyIpv6Blocked: true, PrivateBypassNotImplemented: true })
            Error("payload.configuration.acknowledge");
    }
}





