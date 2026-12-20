using System.Security.Cryptography;
using System.Text.Json;
using AppRoute.Contracts;
using Microsoft.Data.Sqlite;

namespace AppRoute.Service;

internal sealed record DailyMigrationIdentity(string OwnerSid, string InstallRoot, string InstallMarkerSha256, string ManifestSha256);
internal sealed record DailyMigrationInstallation(DailyMigrationIdentity Identity, string Database, string DriverSha256)
{
    internal string OwnerSid => Identity.OwnerSid;
    internal string InstallRoot => Identity.InstallRoot;
    internal string InstallMarkerSha256 => Identity.InstallMarkerSha256;
    internal string ManifestSha256 => Identity.ManifestSha256;
}
internal sealed record DailyMigrationReceipt(
    string Schema,
    Guid RequestId,
    string OwnerSid,
    string InstallRoot,
    string InstallMarkerSha256,
    string ManifestSha256,
    string SourceDatabaseSha256,
    string DatabaseSha256,
    long SavedRevision);
internal interface IDailyMigrationEnvironment
{
    DailyMigrationInstallation VerifyInstallation();
    IDisposable EnterExclusive();
    void VerifyOffline(bool schema3);
    void VerifyPath(string path, bool directory);
}
internal sealed class WindowsDailyMigrationEnvironment : IDailyMigrationEnvironment
{
    private BrokerInstallation? installation;
    public DailyMigrationInstallation VerifyInstallation()
    {
        var current = BrokerInstallation.LoadCurrent(readOnlyExistingRuntime: true);
        installation = current;
        return new(
            new(current.OwnerSid, current.Root, current.InstallMarkerSha256, current.ManifestSha256),
            Path.Combine(current.DataDirectory, "experiment.db"),
            DailyMigration.FileHash(current.DriverImage));
    }
    public IDisposable EnterExclusive() => InstallationMaintenanceLease.Enter(installation ?? throw new InvalidOperationException(), true);
    public void VerifyPath(string path, bool directory)
    {
        BrokerInstallation.AssertProtected(path, directory, requireProtected: directory);
        if (directory)
            BrokerInstallation.AssertTrustedAncestors(path);
    }
    public void VerifyOffline(bool schema3)
    {
        // Candidate SCM is v3 Disabled/Stopped on both sides of migration. Only DB version varies.
        var receipt = ExperimentalQuiescence.Observe(Guid.NewGuid(), new WindowsQuiescenceProbe(expectedStartType: 4, daily: true, dailyRuntime: schema3));
        if (receipt.OwnerSid != installation?.OwnerSid ||
            receipt.InstallMarkerSha256 != installation.InstallMarkerSha256 ||
            receipt.ManifestSha256 != installation.ManifestSha256)
            throw new InvalidDataException("Offline installation identity changed.");
    }
}
internal static class DailyMigrationCli
{
    internal const string Mode = "--daily-migrate-offline", Schema = "Winflux.Daily.Migration.v1";
    // Coordinator-verified test-signed formal native 1.2 candidate, d59-signing.json dated 2026-12-03.
    // Exact single digest only: unsigned bytes are refused. This pin is not an OS trust/load proof.
    // Re-signing/rebuilding requires another explicitly reviewed candidate update.
    internal const string ApprovedNative12Sha256 = "D9926B568D0C856C4F61C13063841D4C52B277D56E659925BF4600BA1A9352A4";
    internal static bool TryParse(string[] args, out Guid request, out string backup)
    {
        request = Guid.Empty;
        backup = "";
        if (args is not [Mode, var id, var path] || !Guid.TryParseExact(id, "D", out request) || request == Guid.Empty)
            return false;
        try
        {
            BrokerInstallation.ValidateLocalPath(path);
            backup = path;
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
    internal static int Run(string[] args, IDailyMigrationEnvironment? environment = null, TextWriter? output = null, TextWriter? error = null)
    {
        output ??= Console.Out;
        error ??= Console.Error;
        if (!TryParse(args, out var request, out var backup))
        {
            error.WriteLine("Winflux migration requires an explicit nonempty D-format request ID and canonical protected backup file.");
            return 2;
        }
        try
        {
            var receipt = Execute(request, backup, environment ?? new WindowsDailyMigrationEnvironment());
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, ExperimentalQuiescence.Json);
            if (bytes.Length > 65536)
                throw new InvalidDataException();
            output.WriteLine(System.Text.Encoding.UTF8.GetString(bytes));
            return 0;
        }
        catch
        {
            error.WriteLine("Winflux offline migration refused or outcome unknown; no success receipt. Retain original backup and inspect closed database version before retry/rollback.");
            return 1;
        }
    }
    internal static DailyMigrationReceipt Execute(Guid request, string backup, IDailyMigrationEnvironment environment)
    {
        if (request == Guid.Empty)
            throw new InvalidDataException();
        BrokerInstallation.ValidateLocalPath(backup);
        var original = environment.VerifyInstallation();
        if (original.DriverSha256 != ApprovedNative12Sha256)
            throw new InvalidDataException("Candidate native 1.2 hash is not the coordinator-approved bytes.");
        if (backup.Equals(original.InstallRoot, StringComparison.OrdinalIgnoreCase) ||
            backup.StartsWith(original.InstallRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Backup must remain outside fixed installation and runtime.");
        environment.VerifyPath(Path.GetDirectoryName(backup)!, true);
        using var lease = environment.EnterExclusive();
        void VerifyInstall()
        {
            if (environment.VerifyInstallation() != original)
                throw new InvalidDataException("Candidate identity changed.");
        }
        VerifyInstall();
        int major = ReadMajor(original.Database);
        if (major is not (2 or 3))
            throw new InvalidDataException("Only explicit schema2 or matching completed schema3 migration accepted.");
        void Offline()
        {
            VerifyInstall();
            environment.VerifyOffline(major == 3);
        }
        Offline();
        var store = DailyMigration.Migrate(original.Database, backup, original.OwnerSid, Offline, environment.VerifyPath, original.Identity);
        var saved = store.Read();
        RoutingStore.ValidateState(saved);
        VerifyInstall();
        environment.VerifyOffline(true);
        environment.VerifyPath(backup, false);
        string source = DailyMigration.FileHash(backup);
        _ = DailyMigration.ReadLegacy(backup, original.OwnerSid);
        // Recheck the recorded source, not just whether some readable schema2 backup exists.
        using (var db = OpenReadOnly(original.Database))
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT source_sha256 FROM daily_migration WHERE id=1";
            if (cmd.ExecuteScalar() as string != source)
                throw new InvalidDataException("Recorded backup changed.");
        }
        var runtime = QuiescenceRuntimeReader.Read(Path.GetDirectoryName(original.Database)!, original.OwnerSid, environment.VerifyPath, daily: true);
        if (runtime.PersistedState != "Stopped")
            throw new InvalidDataException();
        VerifyInstall();
        environment.VerifyOffline(true);
        return new(
            Schema, request, original.OwnerSid, original.InstallRoot, original.InstallMarkerSha256,
            original.ManifestSha256, source, runtime.Files.Single().Sha256, saved.SavedRevision);
    }
    internal static int ReadMajor(string path)
    {
        using var guard = GuardClosed(path);
        using var db = OpenReadOnly(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT protocol_major FROM experimental_format WHERE id=1";
        return checked((int)(long)(cmd.ExecuteScalar() ?? throw new InvalidDataException()));
    }
    internal static FileStream GuardClosed(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            byte[] bytes = new byte[20];
            file.ReadExactly(bytes);
            if (file.Length is < 100 or > 67108864 ||
                !bytes.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) || bytes[18] != 1 ||
                bytes[19] != 1 ||
                new[] { "-journal", "-wal", "-shm" }.Any(s => File.Exists(path + s)))
                throw new InvalidDataException("Closed bounded rollback database required.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
    private static SqliteConnection OpenReadOnly(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 1
        }.ToString());
        try
        {
            db.Open();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }
}
