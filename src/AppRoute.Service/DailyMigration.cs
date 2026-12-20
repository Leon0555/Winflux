using System.Security.Cryptography;
using System.Text;
using AppRoute.Contracts;
using Microsoft.Data.Sqlite;

namespace AppRoute.Service;

internal static class DailyMigration
{
    internal static DailyStore MigrateProtected(BrokerInstallation installation, string backup)
    {
        var environment = new WindowsDailyMigrationEnvironment();
        var current = environment.VerifyInstallation();
        if (current.OwnerSid != installation.OwnerSid ||
            current.InstallRoot != installation.Root ||
            current.ManifestSha256 != installation.ManifestSha256 ||
            current.InstallMarkerSha256 != installation.InstallMarkerSha256)
            throw new InvalidDataException();
        DailyMigrationCli.Execute(Guid.NewGuid(), backup, environment);
        return new(Path.Combine(installation.DataDirectory, "experiment.db"), installation.OwnerSid);
    }
    internal static DailyStore Migrate(
        string path,
        string backup,
        string owner,
        Action verifyOffline,
        Action<string, bool> verifyPath,
        DailyMigrationIdentity? identity = null,
        Action? beforeCommit = null)
    {
        if (Path.GetFullPath(path) == Path.GetFullPath(backup))
            throw new InvalidDataException();
        verifyPath(path, false);
        verifyPath(Path.GetDirectoryName(backup)!, true);
        _ = DailyMigrationCli.ReadMajor(path); // Closed rollback/header proof before any SQLite interpretation.
        // A completed v3 migration is read as v3 only; never reinterpret its body as v2 or mint IDs.
        using (var check = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            check.Open();
            using var cmd = check.CreateCommand();
            cmd.CommandText = "SELECT protocol_major FROM experimental_format WHERE id=1";
            if (cmd.ExecuteScalar() is long major && major == 3)
            {
                var daily = new DailyStore(path, owner);
                cmd.CommandText = "SELECT source_sha256 FROM daily_migration WHERE id=1";
                string hash = cmd.ExecuteScalar() as string ?? throw new InvalidDataException();
                verifyPath(backup, false);
                if (FileHash(backup) != hash)
                    throw new InvalidDataException("Migration backup mismatch.");
                if (identity is not null)
                {
                    verifyOffline();
                    cmd.CommandText = "SELECT body FROM daily_migration_identity WHERE id=1";
                    var recorded = DailyStore.Parse<DailyMigrationIdentity>((byte[])(cmd.ExecuteScalar() ?? throw new InvalidDataException("Missing protected migration identity.")));
                    if (recorded != identity)
                        throw new InvalidDataException("Completed migration installation/manifest mismatch.");
                    var original = ReadLegacy(backup, owner);
                    var saved = daily.Read();
                    if (saved.State != ExperimentalRunState.Stopped ||
                        saved.SavedRevision != original.SavedRevision ||
                        !DailyStore.Bytes(saved.SavedConfiguration).SequenceEqual(DailyStore.Bytes(ConvertConfiguration(original, owner, hash))))
                        throw new InvalidDataException("Completed migration saved configuration changed.");
                }
                return daily;
            }
        }
        verifyOffline();
        ExperimentalBrokerStore.VerifyCurrentFormatReadOnly(path);
        var state = ReadLegacy(path, owner);
        if (state.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped))
            throw new InvalidDataException("Only independently stopped v2 data may migrate.");
        string hashBefore;
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (input.Length > 67108864)
                throw new InvalidDataException("Backup bound.");
            hashBefore = Convert.ToHexString(SHA256.HashData(input));
            input.Position = 0;
            if (File.Exists(backup))
            {
                verifyPath(backup, false);
                if (FileHash(backup) != hashBefore)
                    throw new InvalidDataException("Existing backup is a different source.");
            }
            else
            {
                using (var output = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                verifyPath(backup, false);
            }
        }
        // Keep the exact backup unwritable/undeletable through commit. If it aliases the source
        // (e.g. a hard link), the source's later write-open fails rather than changing both copies.
        using var retainedBackup = DailyMigrationCli.GuardClosed(backup);
        var converted = ConvertConfiguration(state, owner, hashBefore);
        var next = new DailyRoutingState
        {
            State = ExperimentalRunState.Stopped,
            SavedRevision = state.SavedRevision,
            SavedConfiguration = converted,
            ApplyPhase = DailyApplyPhase.None,
            ReasonCode = "daily_migrated_offline"
        };
        DailyStore.ValidateState(next);
        verifyOffline();
        verifyPath(path, false);
        if (FileHash(path) != hashBefore)
            throw new InvalidDataException("Source changed after backup.");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            db.Open();
            using (var durable = db.CreateCommand())
            {
                durable.CommandText = "PRAGMA synchronous=FULL";
                durable.ExecuteNonQuery();
            }
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            // Recheck original owner/state under the same write transaction; no stale v2 writer
            // can commit a legacy mutation after tables are removed by this atomic transition.
            cmd.CommandText = "SELECT sid FROM install_owner WHERE id=1";
            if (cmd.ExecuteScalar() as string != owner)
                throw new InvalidDataException();
            if (FileHash(path, true) != hashBefore || FileHash(backup) != hashBefore)
                throw new InvalidDataException("Original file or backup changed before transaction mutation.");
            cmd.CommandText = "SELECT state FROM experiment WHERE id=1";
            if (cmd.ExecuteScalar() as string != System.Text.Json.JsonSerializer.Serialize(state, ExperimentalBrokerStore.Json))
                throw new InvalidDataException("Source state changed.");
            DailyStore.CreateTables(db, tx, next);
            cmd.CommandText = "INSERT INTO daily_migration VALUES(1,$hash);UPDATE experimental_format SET protocol_major=3,protocol_minor=0,configuration_schema=3 WHERE id=1;DROP TABLE experiment;DROP TABLE mutations";
            cmd.Parameters.AddWithValue("$hash", hashBefore);
            cmd.ExecuteNonQuery();
            if (identity is not null)
            {
                cmd.CommandText = "CREATE TABLE daily_migration_identity(id INTEGER PRIMARY KEY CHECK(id=1),body BLOB NOT NULL);INSERT INTO daily_migration_identity VALUES(1,$identity)";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$identity", DailyStore.Bytes(identity));
                cmd.ExecuteNonQuery();
            }
            beforeCommit?.Invoke();
            tx.Commit();
        }
        return new(path, owner);
    }
    internal static ExperimentalState ReadLegacy(string path, string owner)
    {
        using var guard = DailyMigrationCli.GuardClosed(path);
        ExperimentalBrokerStore.VerifyCurrentFormatReadOnly(path);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT sid FROM install_owner WHERE id=1";
        if (cmd.ExecuteScalar() as string != owner)
            throw new InvalidDataException("Original owner missing or different.");
        cmd.CommandText = "SELECT state FROM experiment WHERE id=1";
        var state = ExperimentalProtocol.Parse<ExperimentalState>(Encoding.UTF8.GetBytes(cmd.ExecuteScalar() as string ?? throw new InvalidDataException()));
        if (ExperimentalValidation.ValidateState(state).Count != 0 || state.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped))
            throw new InvalidDataException("Original schema2 saved state is not independently stopped.");
        return state;
    }
    private static DailyConfiguration? ConvertConfiguration(ExperimentalState state, string owner, string sourceHash)
    {
        if (state.SavedConfiguration is not { } old)
            return null;
        Guid Stable(string kind) => DailyDriverWire.ReadToken(SHA256.HashData(Encoding.UTF8.GetBytes("Winflux.schema3|" + owner + "|" + sourceHash + "|" + kind)).AsSpan(0, 16));
        Guid upstream = Stable("upstream:0");
        var converted = new DailyConfiguration
        {
            SchemaVersion = 3,
            Upstreams = [new() { Id = upstream, Name = "迁移的代理", Kind = old.Proxy.Kind, Ipv4 = old.Proxy.Ipv4, Port = old.Proxy.Port }],
            Rules = old.Rules.Select((r, i) => new DailyRule
            {
                Id = Stable("rule:" + i),
                Executable = r.Executable,
                Enabled = true,
                Action = r.Action,
                UpstreamId = r.Action == ExperimentalAction.Proxy ? upstream : null
            }).ToArray(),
            Acknowledge = old.Acknowledge
        };
        if (DailyRoutingValidation.Validate(converted).Count != 0)
            throw new InvalidDataException("Migrated configuration invalid.");
        return converted;
    }
    internal static string FileHash(string path, bool heldWriteTransaction = false)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, heldWriteTransaction ? FileShare.ReadWrite : FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(input));
    }
}
