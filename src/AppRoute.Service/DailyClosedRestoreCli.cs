using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace AppRoute.Service;

internal sealed record DailyClosedRestoreRequest(
    Guid Operation,
    Guid Run,
    string Manifest,
    string Marker,
    string DatabaseHash,
    string ConfigurationHash,
    long SavedRevision);
internal sealed record DailyClosedRestorePaths(string SourceRuntime, string TargetRuntime);
internal interface IDailyClosedRestoreEnvironment
{
    IDisposable EnterRegistration();
    DailyMigrationIdentity VerifyInstallation();
    void VerifyMaintenance(Guid operation, DailyMigrationIdentity identity);
    void VerifyDisabled(DailyMigrationIdentity identity);
    DailyClosedRestorePaths VerifySource(Guid operation, DailyMigrationIdentity identity);
    IDisposable EnterRuntimeExclusive();
    void VerifyPath(string path, bool directory);
}
internal sealed class WindowsDailyClosedRestoreEnvironment : IDailyClosedRestoreEnvironment
{
    private readonly WindowsDailyMaintenanceConfigurationEnvironment current = new();
    public IDisposable EnterRegistration() => current.EnterRegistration();
    public DailyMigrationIdentity VerifyInstallation()
    {
        var identity = current.VerifyInstallation();
        if (!string.Equals(identity.InstallRoot, BrokerInstallation.ExpectedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Fixed reinstall root required.");
        return identity;
    }
    public void VerifyMaintenance(Guid operation, DailyMigrationIdentity identity) => current.VerifyMaintenance(operation, identity);
    public void VerifyDisabled(DailyMigrationIdentity identity) => current.VerifyDisabledNative(identity);
    public IDisposable EnterRuntimeExclusive() => InstallationMaintenanceLease.Enter(current.Installation, true);
    public void VerifyPath(string path, bool directory)
    {
        BrokerInstallation.AssertProtected(path, directory, requireProtected: directory);
        if (directory)
            BrokerInstallation.AssertTrustedAncestors(path);
    }
    public DailyClosedRestorePaths VerifySource(Guid operation, DailyMigrationIdentity identity)
    {
        string held = Path.Combine(@"C:\ProgramData\Winflux\B0Staging\evidence", "held-v3-" + operation.ToString("N"));
        VerifyPath(held, true);
        string manifest = Path.Combine(held, "SHA256SUMS"), marker = Path.Combine(held, ".winflux-install-owner.json"), owner = Path.Combine(held, "owner-config.json");
        foreach (string path in new[] { manifest, marker, owner })
            VerifyPath(path, false);
        if (Convert.ToHexString(SHA256.HashData(BrokerInstallation.ReadBounded(manifest))) != identity.ManifestSha256 ||
            Convert.ToHexString(SHA256.HashData(BrokerInstallation.ReadBounded(marker))) != identity.InstallMarkerSha256)
            throw new InvalidDataException("Held package identity differs.");
        var config = AppRoute.Contracts.ExperimentalProtocol.Parse<BrokerInstallConfiguration>(BrokerInstallation.ReadBounded(owner));
        BrokerInstallation.ValidateConfiguration(config);
        if (config.OwnerSid != identity.OwnerSid ||
            !config.ManifestSha256.Equals(identity.ManifestSha256, StringComparison.OrdinalIgnoreCase) ||
            !config.InstallMarkerSha256.Equals(identity.InstallMarkerSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Held owner differs.");
        return new(Path.Combine(held, "runtime"), current.Installation.DataDirectory);
    }
}
internal static class DailyClosedRestoreCli
{
    internal const string Mode = "--daily-maintenance-restore-closed", Schema = "Winflux.Daily.ClosedRestore.v1";
    private enum Phase
    {
        Admission, SourceValidation, RuntimeLease, TargetValidation, CreateTarget, RestoredValidation
    }
    private sealed class Progress
    {
        internal Phase Phase;
        internal bool CreationAttempted;
    }
    internal static int Run(string[] args, IDailyClosedRestoreEnvironment? environment = null, TextWriter? output = null, TextWriter? error = null)
    {
        output ??= Console.Out;
        error ??= Console.Error;
        bool Hash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
        if (args is not [Mode, var op, var stopped, var manifest, var marker, var db, var config, var saved] ||
            op.Length != 32 || !op.All(Uri.IsHexDigit) || !Guid.TryParseExact(op, "N", out var operation) ||
            operation == Guid.Empty || stopped.Length != 36 || !Guid.TryParseExact(stopped, "D", out var run) ||
            run == Guid.Empty || !Hash(manifest) || !Hash(marker) || !Hash(db) || !Hash(config) ||
            !long.TryParse(saved, NumberStyles.None, CultureInfo.InvariantCulture, out long revision) ||
            revision < 1)
        {
            error.WriteLine("Winflux closed restore requires operation N, stopped-run D, manifest, marker, database/config SHA256 and positive saved revision; no paths.");
            return 2;
        }
        var progress = new Progress();
        try
        {
            var receipt = Execute(
                new(
                operation, run, manifest.ToUpperInvariant(), marker.ToUpperInvariant(), db.ToUpperInvariant(),
                config.ToUpperInvariant(), revision),
                environment ?? new WindowsDailyClosedRestoreEnvironment(),
                progress);
            output.WriteLine(JsonSerializer.Serialize(receipt, ExperimentalQuiescence.Json));
            return 0;
        }
        catch
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                Schema = "Winflux.Daily.ClosedRestoreFailure.v1",
                OperationId = operation.ToString("N"),
                RunId = run,
                Phase = progress.Phase.ToString(),
                Outcome = progress.CreationAttempted ? "PartialStopNoRetry" : "RejectedBeforeMutation",
                TargetCreationAttempted = progress.CreationAttempted,
                NoRetry = true,
                SourceWritten = false
            }, ExperimentalQuiescence.Json));
            error.WriteLine("Winflux closed restore refused or unknown; preserve source and any target, no retry or start.");
            return 1;
        }
    }
    private static DailyMaintenanceConfigurationReceipt Execute(DailyClosedRestoreRequest request, IDailyClosedRestoreEnvironment env, Progress progress)
    {
        using var registration = env.EnterRegistration();
        var identity = env.VerifyInstallation();
        if (identity.ManifestSha256 != request.Manifest || identity.InstallMarkerSha256 != request.Marker)
            throw new InvalidDataException("Installed pair differs.");
        env.VerifyMaintenance(request.Operation, identity);
        env.VerifyDisabled(identity);
        progress.Phase = Phase.SourceValidation;
        var paths = env.VerifySource(request.Operation, identity);
        string source = Path.Combine(paths.SourceRuntime, "experiment.db"), target = Path.Combine(paths.TargetRuntime, "experiment.db");
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        env.VerifyPath(paths.SourceRuntime, true);
        env.VerifyPath(source, false);
        using var guard = DailyMigrationCli.GuardClosed(source);
        void Match(DailyClosedConfigurationReadback read)
        {
            if (read.RunId != request.Run ||
                read.SavedRevision != request.SavedRevision ||
                read.ConfigurationSha256 != request.ConfigurationHash || read.DatabaseSha256 != request.DatabaseHash)
                throw new InvalidDataException("Closed configuration differs.");
        }
        Match(QuiescenceRuntimeReader.ReadDailyConfiguration(paths.SourceRuntime, identity.OwnerSid, request.Run, env.VerifyPath));
        progress.Phase = Phase.RuntimeLease;
        using var runtime = env.EnterRuntimeExclusive();
        progress.Phase = Phase.TargetValidation;
        env.VerifyPath(paths.TargetRuntime, true);
        if (Directory.EnumerateFileSystemEntries(paths.TargetRuntime).Any())
            throw new InvalidDataException("Target runtime must be empty; no overwrite/recovery.");
        if (env.VerifyInstallation() != identity || env.VerifySource(request.Operation, identity) != paths)
            throw new InvalidDataException();
        env.VerifyMaintenance(request.Operation, identity);
        env.VerifyDisabled(identity);
        progress.Phase = Phase.CreateTarget;
        progress.CreationAttempted = true;
        guard.Position = 0;
        using (var restored = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough))
        {
            guard.CopyTo(restored);
            restored.Flush(true);
        }
        progress.Phase = Phase.RestoredValidation;
        env.VerifyPath(target, false);
        Match(QuiescenceRuntimeReader.ReadDailyConfiguration(paths.TargetRuntime, identity.OwnerSid, request.Run, env.VerifyPath));
        guard.Position = 0;
        if (Convert.ToHexString(SHA256.HashData(guard)) != request.DatabaseHash)
            throw new InvalidDataException("Retained source changed.");
        if (env.VerifyInstallation() != identity || env.VerifySource(request.Operation, identity) != paths)
            throw new InvalidDataException();
        env.VerifyMaintenance(request.Operation, identity);
        env.VerifyDisabled(identity);
        Match(QuiescenceRuntimeReader.ReadDailyConfiguration(paths.TargetRuntime, identity.OwnerSid, request.Run, env.VerifyPath));
        return new(
            Schema, request.Operation.ToString("N"), request.Run, identity.OwnerSid, identity.ManifestSha256,
            identity.InstallMarkerSha256, request.SavedRevision, request.ConfigurationHash, request.DatabaseHash);
    }
}
