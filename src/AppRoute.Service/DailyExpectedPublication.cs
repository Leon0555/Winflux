using AppRoute.Contracts;

namespace AppRoute.Service;

internal interface IDailyPublicationWorker
{
    ExperimentalHostProcessIdentity OriginalIdentity
    {
        get;
    }
    Task<DailyPublishReply> SendPublicationAsync(byte[] body, TimeSpan observationLimit);
}
internal sealed record DailyPublicationServices(RoutingStore Store, string Owner, Func<string, DriverApplicationId> Resolve);
internal sealed class DailyExpectedPublication(
    DailyPublishCommand command,
    RoutePublication candidate,
    DailyRuntimeIdentity prior,
    IBrokerWorker worker,
    ExperimentalHostProcessIdentity workerIdentity,
    DailyRoutingState before)
{
    internal readonly DailyPublishCommand Command = command;
    internal readonly RoutePublication Candidate = candidate;
    internal readonly DailyRuntimeIdentity Prior = prior;
    internal readonly IBrokerWorker Worker = worker;
    internal readonly ExperimentalHostProcessIdentity WorkerIdentity = workerIdentity;
    internal readonly DailyRoutingState Before = before;
    internal DailyRuntimeIdentity Identity => new(
        Candidate.RunId, Candidate.InstanceId, Candidate.Token, Candidate.SavedRevision,
        checked((long)Candidate.NativeRevision), Prior.ListenerPort);
    internal DateTimeOffset ReadyAt;
    internal bool Readback, Rejected, Unknown, Joined;
    internal readonly TaskCompletionSource<PublishOutcome> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
