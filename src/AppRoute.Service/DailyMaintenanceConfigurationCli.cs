using System.Text.Json;

namespace AppRoute.Service;

internal sealed record DailyMaintenanceConfigurationReceipt(
    string Schema,
    string OperationId,
    Guid RunId,
    string OwnerSid,
    string ManifestSha256,
    string InstallMarkerSha256,
    long SavedRevision,
    string ConfigurationSha256,
    string DatabaseSha256);
internal enum DailyMaintenanceReadbackPhase
{
    Registration, InstalledIdentity, MaintenanceIdentity, Disabled, Read, Revalidate
}
internal interface IDailyMaintenanceConfigurationEnvironment
{
    IDisposable EnterRegistration();
    DailyMigrationIdentity VerifyInstallation();
    void VerifyMaintenance(Guid operation, DailyMigrationIdentity identity);
    string VerifyDisabled(DailyMigrationIdentity identity);
    DailyClosedConfigurationReadback Read(Guid run);
}
internal sealed class WindowsDailyMaintenanceConfigurationEnvironment : IDailyMaintenanceConfigurationEnvironment
{
    private DailyStartupAdmission? admission;
    private BrokerInstallation? install;
    internal BrokerInstallation Installation => install ?? throw new InvalidOperationException();
    public IDisposable EnterRegistration()
    {
        DriverDeviceAuthorization.AssertCurrent(true);
        if (!Environment.Is64BitProcess ||
            !string.Equals(
            Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\'),
            BrokerInstallation.ExpectedRoot,
            StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
        return admission = DailyStartupAdmission.EnterMaintenance();
    }
    public DailyMigrationIdentity VerifyInstallation()
    {
        install = BrokerInstallation.LoadCurrent(readOnlyExistingRuntime: true);
        return new(install.OwnerSid, install.Root, install.InstallMarkerSha256, install.ManifestSha256);
    }
    public void VerifyMaintenance(Guid operation, DailyMigrationIdentity identity) => (admission ?? throw new InvalidOperationException()).VerifyMaintenance(operation, identity, Environment.MachineName);
    internal void VerifyDisabledNative(DailyMigrationIdentity identity)
    {
        var probe = new WindowsQuiescenceProbe(expectedStartType: 4, daily: true, dailyRuntime: true);
        var current = probe.VerifyInstallationReadOnly();
        if (current.OwnerSid != identity.OwnerSid ||
            current.InstallRoot != identity.InstallRoot || current.ManifestHash != identity.ManifestSha256 ||
            current.MarkerHash != identity.InstallMarkerSha256)
            throw new InvalidDataException("Disabled installation identity differs.");
        ExperimentalQuiescence.ValidateNative(probe.ObserveNative(current));
    }
    public string VerifyDisabled(DailyMigrationIdentity identity)
    {
        var receipt = ExperimentalQuiescence.Observe(Guid.NewGuid(), new WindowsQuiescenceProbe(expectedStartType: 4, daily: true, dailyRuntime: true));
        if (receipt.OwnerSid != identity.OwnerSid ||
            receipt.InstallRoot != identity.InstallRoot || receipt.ManifestSha256 != identity.ManifestSha256 ||
            receipt.InstallMarkerSha256 != identity.InstallMarkerSha256 || receipt.PersistedState != "Stopped" ||
            receipt.RuntimeFiles.Count != 1 ||
            receipt.RuntimeFiles[0].Path != "runtime/experiment.db")
            throw new InvalidDataException("Disabled installation proof differs.");
        return receipt.RuntimeFiles[0].Sha256;
    }
    public DailyClosedConfigurationReadback Read(Guid run)
    {
        var current = install ?? throw new InvalidOperationException();
        return QuiescenceRuntimeReader.ReadDailyConfiguration(current.DataDirectory, current.OwnerSid, run, (path, directory) =>
        {
            BrokerInstallation.AssertProtected(path, directory, requireProtected: directory);
            if (directory)
                BrokerInstallation.AssertTrustedAncestors(path);
        });
    }
}
internal static class DailyMaintenanceConfigurationCli
{
    internal const string Mode = "--daily-maintenance-configuration-readback", Schema = "Winflux.Daily.MaintenanceConfiguration.v1";
    internal static int Run(string[] args, IDailyMaintenanceConfigurationEnvironment? environment = null, TextWriter? output = null, TextWriter? error = null)
    {
        output ??= Console.Out;
        error ??= Console.Error;
        if (args is not [Mode, var op, var stopped] ||
            op.Length != 32 || !op.All(Uri.IsHexDigit) || !Guid.TryParseExact(op, "N", out var operation) ||
            operation == Guid.Empty || stopped.Length != 36 || !Guid.TryParseExact(stopped, "D", out var run) ||
            run == Guid.Empty)
        {
            error.WriteLine("Winflux maintenance readback requires nonempty operation N and stopped-run D.");
            return 2;
        }
        var phase = DailyMaintenanceReadbackPhase.Registration;
        try
        {
            var receipt = Execute(operation, run, environment ?? new WindowsDailyMaintenanceConfigurationEnvironment(), ref phase);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, ExperimentalQuiescence.Json);
            if (bytes.Length > 4096)
                throw new InvalidDataException();
            output.WriteLine(System.Text.Encoding.UTF8.GetString(bytes));
            return 0;
        }
        catch
        {
            error.WriteLine($"Winflux protected maintenance readback refused or unknown; Phase={phase}; no success receipt.");
            return 1;
        }
    }
    internal static DailyMaintenanceConfigurationReceipt Execute(
        Guid operation,
        Guid run,
        IDailyMaintenanceConfigurationEnvironment env,
        ref DailyMaintenanceReadbackPhase phase)
    {
        if (operation == Guid.Empty || run == Guid.Empty)
            throw new InvalidDataException();
        phase = DailyMaintenanceReadbackPhase.Registration;
        using var gate = env.EnterRegistration();
        phase = DailyMaintenanceReadbackPhase.InstalledIdentity;
        var identity = env.VerifyInstallation();
        phase = DailyMaintenanceReadbackPhase.MaintenanceIdentity;
        env.VerifyMaintenance(operation, identity);
        phase = DailyMaintenanceReadbackPhase.Disabled;
        string before = env.VerifyDisabled(identity);
        phase = DailyMaintenanceReadbackPhase.Read;
        var read = env.Read(run);
        if (read.RunId != run ||
            read.SavedRevision < 1 || read.ConfigurationSha256.Length != 64 || !read.ConfigurationSha256.All(Uri.IsHexDigit) ||
            read.DatabaseSha256.Length != 64 || !read.DatabaseSha256.All(Uri.IsHexDigit) ||
            read.DatabaseSha256 != before)
            throw new InvalidDataException("Closed readback differs.");
        phase = DailyMaintenanceReadbackPhase.Revalidate;
        if (env.VerifyInstallation() != identity)
            throw new InvalidDataException("Installation changed.");
        env.VerifyMaintenance(operation, identity);
        if (env.VerifyDisabled(identity) != read.DatabaseSha256)
            throw new InvalidDataException("Closed database changed.");
        return new(
            Schema, operation.ToString("N"), run, identity.OwnerSid, identity.ManifestSha256,
            identity.InstallMarkerSha256, read.SavedRevision, read.ConfigurationSha256, read.DatabaseSha256);
    }
}
