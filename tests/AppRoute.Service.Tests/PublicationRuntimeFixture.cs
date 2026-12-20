using System.Security.Principal;
using AppRoute.Contracts;
using AppRoute.Service;

internal sealed class PublicationRuntimeFixture : IRoutingRuntime, IDisposable
{
    private readonly RoutePublications maps;
    private readonly DailyDriverSession session;
    private readonly byte[] sid;
    private readonly DriverRelayBinding? relay;
    private readonly Func<string, DriverApplicationId> resolve;
    private readonly Func<bool> gate;
    private Guid journalToken;
    internal PublicationRuntimeFixture(
        RoutePublications maps,
        IExperimentalDriverTransport transport,
        RoutingStore store,
        string owner,
        DriverRelayBinding? relay,
        Func<string, DriverApplicationId> resolve,
        Func<bool> gate)
    {
        this.maps = maps;
        this.relay = relay;
        this.resolve = resolve;
        this.gate = gate;
        var identity = new SecurityIdentifier(owner);
        sid = new byte[identity.BinaryLength];
        identity.GetBinaryForm(sid, 0);
        session = new(transport, (r, b) => store.Journal(journalToken, r, b));
    }
    public bool NativeGateVerified => false; // Publication fixture alone has no original worker/listener proof.
    public bool IsNativeLinked => false;
    public void AbandonPrepared(RoutePublication publication) => maps.Rejected(publication);
    public RoutePublication Prepare(DailyConfiguration c, DailyRoutingState b, long saved) => maps.Prepare(c, sid, relay, saved, checked((ulong)b.NativeRevision! + 1), resolve);
    public Task<PublishOutcome> PublishAsync(RoutePublication candidate, DailyRoutingState before, Func<bool> stopRequested) => Task.Run(() =>
    {
        journalToken = candidate.Token;
        try
        {
            if (!gate())
                return PublishOutcome.Unknown;
            session.Publish(candidate, checked((ulong)before.NativeRevision!.Value), before.ActivePublicationId!.Value, () =>
            {
                if (stopRequested())
                    throw new OperationCanceledException();
                if (!gate())
                    throw new IOException("Original native listener gate unavailable.");
            });
            maps.Published(candidate);
            return PublishOutcome.Observed;
        }
        catch (DriverOperationException)
        {
            if (session.ProveUnchanged(checked((ulong)before.NativeRevision!.Value), before.ActivePublicationId!.Value))
            {
                maps.Rejected(candidate);
                return PublishOutcome.Rejected;
            }
            return PublishOutcome.Unknown;
        }
        catch
        {
            return PublishOutcome.Unknown;
        }
    });
    // This isolated publication fixture cannot attest to real host/process/socket cleanup.
    public Task<bool> StopAsync() => Task.FromResult(false);
    public void Dispose() => session.Dispose();
}
