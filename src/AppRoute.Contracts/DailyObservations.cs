namespace AppRoute.Contracts;

// Tests use only a saved upstream; the diagnostic destination is chosen by the service.
public sealed record DailyTestUpstreamPayload(Guid UpstreamId, long ExpectedSavedRevision);
public enum DailyTestOutcome
{
    Succeeded, Failed, Unavailable
}
public sealed record DailyTestUpstreamResult
{
    public required Guid UpstreamId
    {
        get; init;
    }
    public required long SavedRevision
    {
        get; init;
    }
    public required ExperimentalProxyKind Kind
    {
        get; init;
    }
    public required string Ipv4
    {
        get; init;
    }
    public required int Port
    {
        get; init;
    }
    public required DateTimeOffset TestedAt
    {
        get; init;
    }
    public required DailyTestOutcome Outcome
    {
        get; init;
    }
    public string? ReasonCode
    {
        get; init;
    }
}
// Epoch and sequence identify a bounded read snapshot and make clear replay safe.
public sealed record DailyGetConnectionsPayload(Guid? RuleId, Guid? UpstreamId, int Limit);
public sealed record DailyClearConnectionsPayload(Guid Epoch, long ThroughSequence);
public sealed record DailyClearConnectionsResult(Guid Epoch, long ThroughSequence);
public enum DailyConnectionAvailability
{
    Available, Unavailable
}
public enum DailyConnectionOutcome
{
    Succeeded, Failed
}
public sealed record DailyConnection
{
    public required long Sequence
    {
        get; init;
    }
    public required DateTimeOffset ObservedAt
    {
        get; init;
    }
    public required Guid RunId
    {
        get; init;
    }
    public required Guid RuleId
    {
        get; init;
    }
    public required string Executable
    {
        get; init;
    }
    public required Guid UpstreamId
    {
        get; init;
    }
    // The label at dispatch and the last run revision proved to use that same route.
    // Never expose the upstream endpoint or the destination in a connection record.
    public string? UpstreamName
    {
        get; init;
    }
    public long? ValidThroughRevision
    {
        get; init;
    }
    public required ExperimentalAction Action
    {
        get; init;
    }
    public required DailyConnectionOutcome Outcome
    {
        get; init;
    }
    public string? ReasonCode
    {
        get; init;
    }
}
public sealed record DailyConnectionsResult
{
    public required DailyConnectionAvailability Availability
    {
        get; init;
    }
    public required Guid Epoch
    {
        get; init;
    }
    public required long ThroughSequence
    {
        get; init;
    }
    public required IReadOnlyList<DailyConnection> Connections
    {
        get; init;
    }
}
