namespace AppRoute.Contracts;

/// <summary>Saved user configuration and effective network policy are separate revisions.</summary>
public sealed record WorkspaceState
{
    public Profile? SavedProfile
    {
        get; init;
    }
    public required long SavedRevision
    {
        get; init;
    }
    public required EngineStatus Engine
    {
        get; init;
    }
}

public sealed record SaveProfilePayload(Profile Profile);
public sealed record SaveProfileResult(long SavedRevision);

public static class ServiceOperations
{
    public const string GetState = "get_state";
    public const string SaveProfile = "save_profile";
    public const string ValidateProfile = "validate_profile";
    public const string StartEngine = "start_engine";
    public const string StopEngine = "stop_engine";
}
