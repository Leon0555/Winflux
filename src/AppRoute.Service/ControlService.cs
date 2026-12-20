using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

public sealed class ControlService(ConfigurationStore store, string ownerSid)
{
    public static EngineStatus Unavailable => new()
    {
        Backend = BackendState.Unavailable,
        NetworkLock = LockState.Unavailable,
        ActiveRevision = 0,
        ReasonCode = "backend_not_validated"
    };
    public ServiceResponse Handle(byte[] bytes, string authenticatedSid)
    {
        Guid id = Guid.Empty;
        try
        {
            var request = WireProtocol.Parse(bytes);
            id = request.RequestId;
            if (!string.Equals(authenticatedSid, ownerSid, StringComparison.Ordinal))
                throw new ControlException("unauthorized", "Caller is not the installation owner.");
            if (request.Version != new ProtocolVersion(1, 0))
                throw new ControlException("unsupported_version", "Only protocol 1.0 is supported.");
            object result;
            switch (request.Operation)
            {
                case ServiceOperations.GetState:
                    EmptyPayload(request);
                    result = store.Read();
                    break;
                case ServiceOperations.SaveProfile:
                case ServiceOperations.ValidateProfile:
                    var payload = request.Payload.Deserialize<SaveProfilePayload>(WireProtocol.Json);
                    var errors = ProfileValidator.Validate(payload?.Profile);
                    if (errors.Count != 0)
                        return Failure(id, new("invalid_request", "Profile validation failed.", false, errors[0].Field));
                    if (request.Operation == ServiceOperations.SaveProfile)
                    {
                        if (request.ExpectedRevision is null or < 0)
                            throw new ControlException("invalid_request", "A nonnegative saved expectedRevision is required.");
                        result = store.Save(authenticatedSid, request, payload!.Profile);
                    }
                    else
                        result = new
                        {
                            valid = true
                        };
                    break;
                case ServiceOperations.StartEngine:
                case ServiceOperations.StopEngine:
                    EmptyPayload(request);
                    throw new ControlException("unavailable", "No validated network backend is available.");
                default:
                    throw new ControlException("invalid_request", "Unsupported operation.");
            }
            return new()
            {
                Version = new(1, 0),
                RequestId = id,
                ActiveRevision = 0,
                Success = true,
                Payload = JsonSerializer.SerializeToElement(result, WireProtocol.Json)
            };
        }
        catch (ControlException e)
        {
            return Failure(id, new(e.Code, e.Message, false));
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException or InvalidOperationException or ArgumentException)
        {
            return Failure(id, new("invalid_request", "Malformed request.", false));
        }
        catch (Exception)
        {
            return Failure(id, new("internal_error", "The operation could not be completed; reconcile saved revision before retrying.", false));
        }
    }
    private static void EmptyPayload(ServiceRequest request)
    {
        if (request.ExpectedRevision is not null || (request.Payload.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
            (request.Payload.ValueKind != JsonValueKind.Object || request.Payload.EnumerateObject().Any())))
            throw new ControlException("invalid_request", "Operation does not accept arguments.");
    }
    public static ServiceResponse Failure(Guid id, ProtocolError error) => new() { Version = new(1, 0), RequestId = id, ActiveRevision = 0, Success = false, Error = error };
}
