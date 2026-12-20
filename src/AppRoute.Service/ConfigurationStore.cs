using System.Security.Cryptography;
using System.Text.Json;
using AppRoute.Contracts;
using Microsoft.Data.Sqlite;

namespace AppRoute.Service;

public sealed class ConfigurationStore
{
    private readonly string connectionString;
    public ConfigurationStore(string databasePath)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=DELETE;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS workspace(id INTEGER PRIMARY KEY CHECK(id=1), revision INTEGER NOT NULL, profile TEXT);
            INSERT OR IGNORE INTO workspace VALUES(1,0,NULL);
            CREATE TABLE IF NOT EXISTS requests(sequence INTEGER PRIMARY KEY AUTOINCREMENT, sid TEXT NOT NULL, request_id TEXT NOT NULL, hash TEXT NOT NULL, revision INTEGER NOT NULL, UNIQUE(sid,request_id));
            """;
        command.ExecuteNonQuery();
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }
    public WorkspaceState Read()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT revision,profile FROM workspace WHERE id=1";
        using var row = command.ExecuteReader();
        if (!row.Read())
            throw new InvalidDataException();
        return new WorkspaceState
        {
            SavedRevision = row.GetInt64(0),
            SavedProfile = row.IsDBNull(1) ? null : JsonSerializer.Deserialize<Profile>(row.GetString(1), WireProtocol.Json),
            Engine = ControlService.Unavailable
        };
    }
    public SaveProfileResult Save(string sid, ServiceRequest request, Profile profile)
    {
        string hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, WireProtocol.Json)));
        using var db = Open();
        using var transaction = db.BeginTransaction(); // Immediate write transaction; serializes revision check and mutation.
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT hash,revision FROM requests WHERE sid=$sid AND request_id=$id";
        command.Parameters.AddWithValue("$sid", sid);
        command.Parameters.AddWithValue("$id", request.RequestId.ToString());
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (reader.GetString(0) != hash)
                    throw new ControlException("invalid_request", "Request ID was already used for a different request.");
                return new SaveProfileResult(reader.GetInt64(1));
            }
        }
        command.CommandText = "SELECT revision FROM workspace WHERE id=1";
        long revision = (long)command.ExecuteScalar()!;
        if (request.ExpectedRevision != revision)
            throw new ControlException("revision_conflict", "Saved revision has changed.");
        long next = checked(revision + 1);
        command.CommandText = "UPDATE workspace SET revision=$revision,profile=$profile WHERE id=1; INSERT INTO requests(sid,request_id,hash,revision) VALUES($sid,$id,$hash,$revision); DELETE FROM requests WHERE sequence NOT IN (SELECT sequence FROM requests ORDER BY sequence DESC LIMIT 1024);";
        command.Parameters.AddWithValue("$revision", next);
        command.Parameters.AddWithValue("$profile", JsonSerializer.Serialize(profile, WireProtocol.Json));
        command.Parameters.AddWithValue("$hash", hash);
        command.ExecuteNonQuery();
        transaction.Commit();
        return new SaveProfileResult(next);
    }
}

public sealed class ControlException(string code, string safeMessage) : Exception(safeMessage)
{
    public string Code { get; } = code;
}
