using System.Text.Json;
using AppRoute.Contracts;
using Microsoft.Data.Sqlite;

namespace AppRoute.Service;

internal sealed class ExperimentalBrokerException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

internal sealed class ExperimentalBrokerStore
{
    private readonly string connection;
    private readonly Action? beforeStateWrite;
    private readonly bool compatible, newlyCreated;
    internal ExperimentalBrokerStore(string path, Action? beforeStateWrite = null)
    {
        this.beforeStateWrite = beforeStateWrite;
        connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        newlyCreated = !File.Exists(path);
        if (!newlyCreated)
        {
            try
            {
                VerifyCurrentFormatReadOnly(path);
                compatible = true;
            }
            catch (Exception e) when (e is SqliteException or InvalidDataException or IOException)
            {
                compatible = false;
            }
            return; // Never run CREATE/INSERT/PRAGMA on an existing old/ambiguous store.
        }
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS experiment(id INTEGER PRIMARY KEY CHECK(id=1),state TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS mutations(sid TEXT NOT NULL,id TEXT NOT NULL,fingerprint TEXT NOT NULL,response TEXT NOT NULL,PRIMARY KEY(sid,id));
            CREATE TABLE IF NOT EXISTS install_owner(id INTEGER PRIMARY KEY CHECK(id=1),sid TEXT NOT NULL);
            CREATE TABLE experimental_format(id INTEGER PRIMARY KEY CHECK(id=1),protocol_major INTEGER NOT NULL,protocol_minor INTEGER NOT NULL,configuration_schema INTEGER NOT NULL);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO experimental_format VALUES(1,$major,$minor,$schema)";
        cmd.Parameters.AddWithValue("$major", ExperimentalProtocol.Major);
        cmd.Parameters.AddWithValue("$minor", ExperimentalProtocol.Minor);
        cmd.Parameters.AddWithValue("$schema", ExperimentalProtocol.SchemaVersion);
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        cmd.CommandText = "INSERT OR IGNORE INTO experiment VALUES(1,$state)";
        cmd.Parameters.AddWithValue("$state", JsonSerializer.Serialize(new ExperimentalState { State = ExperimentalRunState.Idle, SavedRevision = 0 }, Json));
        cmd.ExecuteNonQuery();
        compatible = true;
    }
    internal static readonly JsonSerializerOptions Json = ExperimentalProtocol.CreateJsonOptions();
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        db.Open();
        return db;
    }
    internal void BindOwner(string sid)
    {
        if (!compatible)
            throw new InvalidDataException("Experimental store format incompatible.");
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = newlyCreated ? "INSERT OR IGNORE INTO install_owner VALUES(1,$sid); SELECT sid FROM install_owner WHERE id=1" : "SELECT sid FROM install_owner WHERE id=1";
        cmd.Parameters.AddWithValue("$sid", sid);
        if (cmd.ExecuteScalar() is not string stored || stored != sid)
            throw new InvalidDataException("Experiment store belongs to another installation owner or lacks binding.");
        tx.Commit();
    }
    internal ExperimentalState Read()
    {
        if (!compatible)
            throw new InvalidDataException("Experimental store format incompatible; no migration.");
        try
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT state FROM experiment WHERE id=1";
            if (cmd.ExecuteScalar() is not string json)
                throw new InvalidDataException("Experimental state absent.");
            var state = ExperimentalProtocol.Parse<ExperimentalState>(System.Text.Encoding.UTF8.GetBytes(json));
            if (ExperimentalValidation.ValidateState(state).Count != 0)
                throw new InvalidDataException("Experimental state schema incompatible.");
            return state;
        }
        catch (SqliteException e)
        {
            throw new InvalidDataException("Experimental store unreadable.", e);
        }
    }
    internal ExperimentalResponse? Lookup(string sid, Guid id, string fingerprint)
    {
        if (!compatible)
            throw new InvalidDataException("Experimental store incompatible.");
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT fingerprint,response FROM mutations WHERE sid=$sid AND id=$id";
        cmd.Parameters.AddWithValue("$sid", sid);
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var row = cmd.ExecuteReader();
        if (!row.Read())
            return null;
        if (row.GetString(0) != fingerprint)
            throw new ExperimentalBrokerException(ExperimentalProtocol.RequestIdConflict);
        var response = ExperimentalProtocol.Parse<ExperimentalResponse>(System.Text.Encoding.UTF8.GetBytes(row.GetString(1)));
        if (ExperimentalValidation.ValidateResponse(response, id).Count != 0)
            throw new InvalidDataException("Stored experimental response incompatible.");
        return response;
    }
    internal void SaveState(ExperimentalState state)
    {
        if (!compatible)
            throw new InvalidDataException();
        beforeStateWrite?.Invoke();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE experiment SET state=$s WHERE id=1";
        cmd.Parameters.AddWithValue("$s", JsonSerializer.Serialize(state, Json));
        cmd.ExecuteNonQuery();
    }
    internal void ArchiveRecoveryIntent(Guid run, byte[] bytes)
    {
        if (!compatible || run == Guid.Empty || bytes.Length is 0 or > ExperimentalProtocol.MaximumFrameBytes)
            throw new InvalidDataException();
        var intent = ExperimentalProtocol.Parse<PrivateWorkerRun>(bytes);
        if (intent.RunId != run)
            throw new InvalidDataException();
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS recovery_intents(run TEXT PRIMARY KEY,intent BLOB NOT NULL); SELECT intent FROM recovery_intents WHERE run=$run";
        cmd.Parameters.AddWithValue("$run", run.ToString("D"));
        var prior = cmd.ExecuteScalar();
        if (prior is byte[] saved && !saved.SequenceEqual(bytes))
            throw new InvalidDataException("Recovery archive identity conflict.");
        cmd.CommandText = "INSERT OR IGNORE INTO recovery_intents VALUES($run,$intent); DELETE FROM recovery_intents WHERE rowid NOT IN (SELECT rowid FROM recovery_intents ORDER BY rowid DESC LIMIT 16)";
        cmd.Parameters.AddWithValue("$intent", bytes);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
    internal void Commit(string sid, Guid id, string fingerprint, ExperimentalResponse response, ExperimentalState state)
    {
        if (!compatible)
            throw new InvalidDataException();
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM mutations";
        // No active-lifetime eviction: refuse further mutations at a hard resource bound.
        if ((long)cmd.ExecuteScalar()! >= 4096)
            throw new ExperimentalBrokerException(ExperimentalProtocol.Unavailable);
        cmd.CommandText = "INSERT INTO mutations VALUES($sid,$id,$f,$r); UPDATE experiment SET state=$s WHERE id=1";
        cmd.Parameters.AddWithValue("$sid", sid);
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$f", fingerprint);
        cmd.Parameters.AddWithValue("$r", JsonSerializer.Serialize(response, Json));
        cmd.Parameters.AddWithValue("$s", JsonSerializer.Serialize(state, Json));
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
    internal static void VerifyCurrentFormatReadOnly(string path, QuiescenceTrace? trace = null)
    {
        using var guard = QuiescenceTrace.Own(trace, QuiescencePhase.FormatGuardOpen, QuiescencePhase.FormatGuardDispose,
            () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        QuiescenceTrace.Call(trace, QuiescencePhase.FormatHeader, () =>
        {
            byte[] header = new byte[20];
            guard.Value.ReadExactly(header);
            if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) || header[18] != 1 || header[19] != 1 ||
                new[] { "-journal", "-wal", "-shm" }.Any(suffix => File.Exists(path + suffix)))
                throw new InvalidDataException("Closed rollback store required.");
        });
        using var db = QuiescenceTrace.Own(trace, QuiescencePhase.FormatConnectionCreate, QuiescencePhase.FormatDispose,
            () => new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                Cache = SqliteCacheMode.Private,
                DefaultTimeout = 1
            }.ToString()));
        QuiescenceTrace.Call(trace, QuiescencePhase.FormatReadOnlyOpen, db.Value.Open);
        QuiescenceTrace.Call(trace, QuiescencePhase.FormatSelect, () =>
        {
            using var cmd = db.Value.CreateCommand();
            cmd.CommandText = "SELECT protocol_major,protocol_minor,configuration_schema FROM experimental_format WHERE id=1";
            using var row = cmd.ExecuteReader();
            if (!row.Read() ||
                row.GetInt32(0) != ExperimentalProtocol.Major || row.GetInt32(1) != ExperimentalProtocol.Minor ||
                row.GetInt32(2) != ExperimentalProtocol.SchemaVersion || row.Read())
                throw new InvalidDataException("Old experimental database is not migrated.");
        });
    }
}
