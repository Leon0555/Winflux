using System.Security.Cryptography;
using AppRoute.Contracts;

namespace AppRoute.Service;

// Service-private preparation only. This is not a GUI operation, worker command loop, or native
// dispatcher. First-start uses the same validation before its existing initial publication.
internal sealed record DailyPrepareRequest(string Schema, Guid? OperationId, Guid RunId, Guid InstanceId,
    ulong ExpectedNativeRevision, Guid ExpectedPublicationId, Guid PublicationId, ulong NativeRevision,
    long SavedRevision, DailyConfiguration Configuration, byte[] StageTemplate)
{
    internal const string CurrentSchema = "Winflux.Daily.PrepareCandidate.v1";
    internal static DailyPrepareRequest From(RoutePublication publication, Guid? operation = null, Guid expectedToken = default)
        => new(
            CurrentSchema, operation, publication.RunId, publication.InstanceId, publication.NativeRevision - 1,
            expectedToken, publication.Token, publication.NativeRevision, publication.SavedRevision,
            publication.Configuration, publication.StageBytes);
}
internal sealed record DailyPreparedReceipt(
    string Schema,
    string Phase,
    Guid? OperationId,
    Guid RunId,
    Guid InstanceId,
    ulong ExpectedNativeRevision,
    Guid ExpectedPublicationId,
    Guid PublicationId,
    ulong NativeRevision,
    long SavedRevision,
    string StageTemplateSha256);
internal sealed record DailyPreparedOriginal(RoutePublication Publication, DailyPreparedReceipt Receipt);
internal sealed class DailyPreparationBoundary(
    RoutePublications maps,
    RoutingStore store,
    byte[] owner,
    DriverRelayBinding heldListener,
    Func<string, DriverApplicationId> resolve,
    Action verifyOriginal)
{
    private readonly object sync = new();
    private readonly byte[] sid = owner.ToArray();
    internal DailyPreparedReceipt Prepare(byte[] body)
        => PrepareOriginal(body).Receipt;
    internal DailyPreparedOriginal PrepareOriginal(byte[] body)
    {
        lock (sync)
        {
            var request = RoutingStore.Parse<DailyPrepareRequest>(body);
            if (request.Schema != DailyPrepareRequest.CurrentSchema ||
                request.OperationId == Guid.Empty || request.RunId == Guid.Empty || request.InstanceId == Guid.Empty ||
                request.PublicationId == Guid.Empty || request.NativeRevision == 0 || request.SavedRevision < 1 ||
                request.StageTemplate?.Length != DailyDriverWire.StageBytes)
                throw new InvalidDataException("Invalid private preparation request.");
            verifyOriginal();
            // Preparation must refer to an existing durable intent; never create one implicitly.
            store.VerifyPrepared(request);
            var candidate = maps.ImportPrepared(request, sid, heldListener, resolve);
            verifyOriginal();
            return new(
                candidate,
                new(
                "Winflux.Daily.PreparedCandidate.v1",
                "PreparedOnly",
                request.OperationId,
                candidate.RunId,
                candidate.InstanceId,
                request.ExpectedNativeRevision,
                request.ExpectedPublicationId,
                candidate.Token,
                candidate.NativeRevision,
                candidate.SavedRevision,
                Convert.ToHexString(SHA256.HashData(candidate.StageBytes))));
        }
    }
}
