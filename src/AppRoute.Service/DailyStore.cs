using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AppRoute.Contracts;
using Microsoft.Data.Sqlite;

namespace AppRoute.Service;

internal sealed class DailyStore
{
    internal static readonly JsonSerializerOptions Json = Options();
    private static JsonSerializerOptions Options() => DailyRoutingProtocol.CreateJsonOptions();
    internal static byte[] Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);
    internal static T Parse<T>(byte[] bytes)
    {
        if (bytes.Length is 0 or > ExperimentalProtocol.MaximumFrameBytes)
            throw new JsonException("Daily frame bound.");
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException e)
        {
            throw new JsonException("Invalid UTF-8.", e);
        }
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        WireProtocol.RejectDuplicates(doc.RootElement);
        return doc.RootElement.Deserialize<T>(Json) ?? throw new JsonException();
    }
    private readonly string path, owner;
    internal DailyStore(string path, string owner)
    {
        this.path = path;
        this.owner = owner;
        if (!File.Exists(path))
            throw new InvalidDataException("Explicit initialization/migration required.");
        using (var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            byte[] header = new byte[20];
            guard.ReadExactly(header);
            if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) ||
                header[18] != 1 || header[19] != 1 ||
                new[] { "-journal", "-wal", "-shm" }.Any(s => File.Exists(path + s)))
                throw new InvalidDataException("Closed rollback database required.");
        }
        using var db = Open();
        Verify(db, owner);
        ValidateState(Read());
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1 }.ToString());
        db.Open();
        return db;
    }
    private static void Verify(SqliteConnection db, string owner)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT protocol_major,protocol_minor,configuration_schema FROM experimental_format WHERE id=1";
        using (var row = cmd.ExecuteReader())
        {
            if (!row.Read() || row.GetInt32(0) != 3 || row.GetInt32(1) != 0 || row.GetInt32(2) != 3 || row.Read())
                throw new InvalidDataException("Exact v3 store required.");
        }
        cmd.CommandText = "SELECT sid FROM install_owner WHERE id=1";
        if (cmd.ExecuteScalar() is not string sid || sid != owner)
            throw new UnauthorizedAccessException("Store owner mismatch.");
    }
    internal static void CreateTables(SqliteConnection db, SqliteTransaction tx, DailyRoutingState state)
    {
        ValidateState(state);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE daily_state(id INTEGER PRIMARY KEY CHECK(id=1),body BLOB NOT NULL);
            CREATE TABLE daily_requests(sid TEXT NOT NULL,id TEXT NOT NULL,fingerprint TEXT NOT NULL,response BLOB NOT NULL,PRIMARY KEY(sid,id));
            CREATE TABLE daily_publications(token TEXT PRIMARY KEY,run TEXT NOT NULL,instance TEXT NOT NULL,revision INTEGER NOT NULL,configuration BLOB NOT NULL,ordinal_map BLOB NOT NULL,stage_template BLOB NOT NULL,stage_request BLOB,activate_request BLOB);
            CREATE TABLE daily_migration(id INTEGER PRIMARY KEY CHECK(id=1),source_sha256 TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO daily_state VALUES(1,$body)";
        cmd.Parameters.AddWithValue("$body", Bytes(state));
        cmd.ExecuteNonQuery();
    }
    internal static DailyStore CreateOffline(string path, string owner)
    {
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            db.Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "CREATE TABLE experimental_format(id INTEGER PRIMARY KEY,protocol_major INTEGER,protocol_minor INTEGER,configuration_schema INTEGER);INSERT INTO experimental_format VALUES(1,3,0,3);CREATE TABLE install_owner(id INTEGER PRIMARY KEY,sid TEXT NOT NULL);INSERT INTO install_owner VALUES(1,$owner)";
            cmd.Parameters.AddWithValue("$owner", owner);
            cmd.ExecuteNonQuery();
            CreateTables(db, tx, new()
            {
                State = ExperimentalRunState.Stopped,
                SavedRevision = 0,
                ApplyPhase = DailyApplyPhase.None
            });
            tx.Commit();
        }
        return new(path, owner);
    }
    internal DailyRoutingState Read()
    {
        using var db = Open();
        Verify(db, owner);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT body FROM daily_state WHERE id=1";
        var state = Parse<DailyRoutingState>((byte[])cmd.ExecuteScalar()!);
        ValidateState(state);
        return state;
    }
    internal void WriteState(DailyRoutingState state)
    {
        ValidateState(state);
        using var db = Open();
        Verify(db, owner);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE daily_state SET body=$body WHERE id=1";
        cmd.Parameters.AddWithValue("$body", Bytes(state));
        cmd.ExecuteNonQuery();
    }
    // A failed initial bridge open leaves a single prepared generation, never a
    // dispatched Stage or Activate. This alone is not evidence that the driver failed.
    internal bool HasOnlyInitialPreparation(DailyRoutingState state)
    {
        if (state.RunId is not { } run || state.SavedConfiguration is null)
            return false;
        using var db = Open();
        Verify(db, owner);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT revision,instance,token,configuration,stage_template,stage_request,activate_request FROM daily_publications WHERE run=$run LIMIT 2";
        cmd.Parameters.AddWithValue("$run", run.ToString("D"));
        using var row = cmd.ExecuteReader();
        if (!row.Read() || row.GetInt64(0) != 1 || !Guid.TryParseExact(row.GetString(1), "D", out var instance) || instance == Guid.Empty ||
            !Guid.TryParseExact(row.GetString(2), "D", out var token) || token == Guid.Empty ||
            !Bytes(state.SavedConfiguration).SequenceEqual((byte[])row[3]) || !row.IsDBNull(5) || !row.IsDBNull(6))
            return false;
        byte[] template = (byte[])row[4];
        return ValidInitialTemplate(template, token) && !row.Read();
    }
    internal void WriteRestartState(DailyRoutingState before, DailyRoutingState after)
    {
        ValidateState(after);
        using var db = Open();
        Verify(db, owner);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE daily_state SET body=$body WHERE id=1 AND body=$prior";
        cmd.Parameters.AddWithValue("$body", Bytes(after));
        cmd.Parameters.AddWithValue("$prior", Bytes(before));
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidDataException("Run changed during restart checks.");
    }
    internal ExperimentalResponse? Lookup(Guid id, string fingerprint)
    {
        using var db = Open();
        Verify(db, owner);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT fingerprint,response FROM daily_requests WHERE sid=$sid AND id=$id";
        cmd.Parameters.AddWithValue("$sid", owner);
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        using var row = cmd.ExecuteReader();
        if (!row.Read())
            return null;
        if (row.GetString(0) != fingerprint)
            throw new ExperimentalBrokerException("request_id_conflict");
        var response = Parse<ExperimentalResponse>((byte[])row[1]);
        if (response.Version != new ExperimentalVersion(3, 0) ||
            response.RequestId != id ||
            response.Success && (response.Payload is null || response.Error is not null) ||
            !response.Success && (response.Payload is not null || response.Error is null))
            throw new InvalidDataException("Invalid persisted v3 response.");
        return response;
    }
    internal void Commit(
        Guid id,
        string fingerprint,
        ExperimentalResponse response,
        DailyRoutingState state,
        DailyPublication? candidate = null,
        DailyRoutingState? previous = null)
    {
        ValidateState(state);
        using var db = Open();
        Verify(db, owner);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (previous is not null)
        {
            cmd.CommandText = "SELECT body FROM daily_state WHERE id=1";
            if (!((byte[])cmd.ExecuteScalar()!).SequenceEqual(Bytes(previous)))
                throw new ExperimentalBrokerException("revision_conflict");
        }
        // The primary key (sid,id) is the durable replay guard. A lifetime count must
        // never gate a new command, especially Stop. Keep receipts in the v3 format.
        if (previous is { State: ExperimentalRunState.Stopped, RunId: { } stopped } &&
            state.State == ExperimentalRunState.Starting && state.ApplyPhase == DailyApplyPhase.None &&
            state.RunId is { } next && next != stopped && candidate is null && AcceptedRun(response) == next &&
            state.SavedRevision == previous.SavedRevision &&
            Bytes(state.SavedConfiguration).SequenceEqual(Bytes(previous.SavedConfiguration)))
            ReclaimStoppedPublications(cmd, stopped);
        if (candidate is not null)
        {
            cmd.CommandText = "SELECT COUNT(*) FROM daily_publications";
            if ((long)cmd.ExecuteScalar()! >= 256)
                throw new InvalidDataException("Publication journal capacity.");
            cmd.CommandText = "INSERT INTO daily_publications(token,run,instance,revision,configuration,ordinal_map,stage_template) VALUES($token,$run,$instance,$revision,$config,$ordinals,$template)";
            cmd.Parameters.AddWithValue("$token", candidate.Token.ToString("D"));
            cmd.Parameters.AddWithValue("$run", candidate.RunId.ToString("D"));
            cmd.Parameters.AddWithValue("$instance", candidate.InstanceId.ToString("D"));
            cmd.Parameters.AddWithValue("$revision", checked((long)candidate.NativeRevision));
            cmd.Parameters.AddWithValue("$config", Bytes(candidate.Configuration));
            cmd.Parameters.AddWithValue("$ordinals", Bytes(candidate.Ordinals));
            cmd.Parameters.AddWithValue("$template", candidate.StageBytes);
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
        }
        cmd.CommandText = "INSERT INTO daily_requests VALUES($sid,$id,$fingerprint,$response);UPDATE daily_state SET body=$body WHERE id=1";
        cmd.Parameters.AddWithValue("$sid", owner);
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        cmd.Parameters.AddWithValue("$fingerprint", fingerprint);
        cmd.Parameters.AddWithValue("$response", Bytes(response));
        cmd.Parameters.AddWithValue("$body", Bytes(state));
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
    private static Guid? AcceptedRun(ExperimentalResponse receipt)
        => receipt.Success &&
            receipt.Error is null && receipt.Version == new ExperimentalVersion(3, 0) && receipt.RequestId != Guid.Empty &&
            receipt.Payload is { } payload && payload.ValueKind == JsonValueKind.Object &&
            payload.EnumerateObject().Count() == 1 && payload.TryGetProperty("runId", out var run) &&
            run.TryGetGuid(out var id) && id != Guid.Empty ? id : null;
    private void ReclaimStoppedPublications(SqliteCommand cmd, Guid stopped)
    {
        // Normally only the just-confirmed run is present. Its removal needs no receipt
        // scan. An old installation may also contain a sequence of earlier runs.
        cmd.CommandText = "SELECT 1 FROM daily_publications WHERE run<>$last LIMIT 1";
        cmd.Parameters.AddWithValue("$last", stopped.ToString("D"));
        bool legacy = cmd.ExecuteScalar() is not null;
        cmd.Parameters.Clear();
        if (!legacy)
        {
            cmd.CommandText = "DELETE FROM daily_publications WHERE run=$last";
            cmd.Parameters.AddWithValue("$last", stopped.ToString("D"));
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
            return;
        }
        // All pre-reclamation installations had at most 4096 receipts. Only their
        // original prefix can corroborate that legacy chain. Newer rows cannot push
        // the old evidence out of the scan or make a missing receipt count as proof.
        // Start/Stop receipts have the same shape: they corroborate a run, never prove Start.
        var accepted = new HashSet<string>();
        cmd.CommandText = "SELECT response FROM daily_requests NOT INDEXED WHERE sid=$owner ORDER BY rowid LIMIT 4096";
        cmd.Parameters.AddWithValue("$owner", owner);
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                try
                {
                    var receipt = Parse<ExperimentalResponse>((byte[])rows[0]);
                    if (AcceptedRun(receipt) is { } id)
                        accepted.Add(id.ToString("D"));
                }
                catch (JsonException) { }
            }
        }
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT run,instance,revision,token,stage_template,stage_request,activate_request FROM daily_publications ORDER BY rowid LIMIT 257";
        bool chain = true;
        int publications = 0;
        string? current = null, instance = null;
        long revision = 0;
        var seen = new HashSet<string>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
            {
                string run = rows.GetString(0), worker = rows.GetString(1);
                long next = rows.GetInt64(2);
                if (++publications > 256 ||
                    !Guid.TryParseExact(run, "D", out var parsed) || parsed == Guid.Empty ||
                    !Guid.TryParseExact(worker, "D", out var parsedWorker) || parsedWorker == Guid.Empty)
                    chain = false;
                if (run != current)
                {
                    if (!seen.Add(run) || !accepted.Contains(run) || next != 1 || !FirstGenerationIntent(rows))
                        chain = false;
                    current = run;
                    instance = worker;
                    revision = 1;
                }
                else if (worker != instance || next < revision || next > revision + 1)
                    chain = false;
                revision = next;
            }
        bool closedChain = chain && publications > 0 && current == stopped.ToString("D");
        var ended = closedChain ? seen : new HashSet<string>();
        ended.Add(stopped.ToString("D"));
        cmd.CommandText = "DELETE FROM daily_publications WHERE run=$stopped";
        var parameter = cmd.Parameters.Add("$stopped", SqliteType.Text);
        foreach (string run in ended)
        {
            parameter.Value = run;
            cmd.ExecuteNonQuery();
        }
        cmd.Parameters.Clear();
    }
    private static bool ValidInitialTemplate(byte[] template, Guid token)
    {
        ulong U64(int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(template.AsSpan(offset));
        uint U32(int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(template.AsSpan(offset));
        return template.Length == DailyDriverWire.StageBytes && U32(0) == 0x31525241 && U32(4) == 0x00020001 &&
            U32(8) == DailyDriverWire.StageBytes && U32(12) == (uint)DriverCommand.Stage && U64(24) == 0 && U64(32) == 1 &&
            DailyDriverWire.ReadToken(template.AsSpan(33176)) == token;
    }
    private static bool FirstGenerationIntent(SqliteDataReader row)
    {
        try
        {
            if (!Guid.TryParseExact(row.GetString(3), "D", out var token) || token == Guid.Empty || row.IsDBNull(4) || row.IsDBNull(5) || row.IsDBNull(6))
                return false;
            byte[] template = (byte[])row[4], stage = (byte[])row[5], activate = (byte[])row[6];
            ulong U64(byte[] bytes, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset));
            if (!ValidInitialTemplate(template, token) || stage.Length != template.Length || activate.Length != 48 || U64(stage, 16) == 0)
                return false;
            var expected = template.ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(expected.AsSpan(16), U64(stage, 16));
            return expected.SequenceEqual(stage) &&
                U64(activate, 16) > U64(stage, 16) &&
                DailyDriverWire.Encode(new(DriverCommand.Activate, U64(activate, 16), 0, 1)).SequenceEqual(activate);
        }
        catch (Exception error) when (error is ArgumentException or InvalidCastException or InvalidDataException)
        {
            return false;
        }
    }
    internal void Journal(Guid token, DriverRequest request, byte[] bytes)
    {
        if (request.Command is not (DriverCommand.Stage or DriverCommand.Activate) ||
            !bytes.SequenceEqual(DailyDriverWire.Encode(request)) ||
            request.Command == DriverCommand.Stage && request.PublicationId != token)
            throw new InvalidDataException();
        using var db = Open();
        Verify(db, owner);
        using var cmd = db.CreateCommand();
        string column = request.Command == DriverCommand.Stage ? "stage_request" : "activate_request";
        cmd.Parameters.AddWithValue("$token", token.ToString("D"));
        cmd.CommandText = "SELECT stage_template FROM daily_publications WHERE token=$token";
        var template = cmd.ExecuteScalar() as byte[] ?? throw new InvalidDataException("Missing prepared publication.");
        if (request.Command == DriverCommand.Stage)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(template.AsSpan(16), request.RequestId);
            if (!template.SequenceEqual(bytes))
                throw new InvalidDataException("Stage differs from frozen preparation.");
        }
        cmd.CommandText = $"UPDATE daily_publications SET {column}=$bytes WHERE token=$token AND revision=$revision AND {column} IS NULL";
        cmd.Parameters.AddWithValue("$bytes", bytes);
        cmd.Parameters.AddWithValue("$revision", checked((long)request.Revision));
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidDataException("Missing/duplicate original publication intent.");
    }
    internal void PrepareStart(DailyPublication candidate)
    {
        using var db = Open();
        Verify(db, owner);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT body FROM daily_state WHERE id=1";
        var state = Parse<DailyRoutingState>((byte[])cmd.ExecuteScalar()!);
        if (state.State != ExperimentalRunState.Starting ||
            state.RunId != candidate.RunId || state.SavedRevision != candidate.SavedRevision ||
            !Bytes(state.SavedConfiguration!).SequenceEqual(Bytes(candidate.Configuration)))
            throw new InvalidDataException("Original accepted start changed.");
        cmd.CommandText = "SELECT COUNT(*) FROM daily_publications";
        if ((long)cmd.ExecuteScalar()! >= 256)
            throw new InvalidDataException("Publication journal capacity.");
        cmd.CommandText = "INSERT INTO daily_publications(token,run,instance,revision,configuration,ordinal_map,stage_template) VALUES($token,$run,$instance,$revision,$config,$ordinals,$template)";
        cmd.Parameters.AddWithValue("$token", candidate.Token.ToString("D"));
        cmd.Parameters.AddWithValue("$run", candidate.RunId.ToString("D"));
        cmd.Parameters.AddWithValue("$instance", candidate.InstanceId.ToString("D"));
        cmd.Parameters.AddWithValue("$revision", checked((long)candidate.NativeRevision));
        cmd.Parameters.AddWithValue("$config", Bytes(candidate.Configuration));
        cmd.Parameters.AddWithValue("$ordinals", Bytes(candidate.Ordinals));
        cmd.Parameters.AddWithValue("$template", candidate.StageBytes);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
    internal void VerifyReady(DailyRuntimeIdentity value)
        => VerifyPublicationEvidence(value, null);
    internal void VerifyPrepared(DailyPrepareRequest value)
    {
        using var db = Open();
        Verify(db, owner);
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT body FROM daily_state WHERE id=1";
        var state = Parse<DailyRoutingState>((byte[])cmd.ExecuteScalar()!);
        ValidateState(state);
        bool initial = state.State == ExperimentalRunState.Starting &&
            state.ApplyPhase == DailyApplyPhase.None && value.OperationId is null && value.ExpectedNativeRevision == 0 &&
            value.ExpectedPublicationId == Guid.Empty && value.NativeRevision == 1;
        bool applying = state.State == ExperimentalRunState.Unknown &&
            state.ApplyPhase == DailyApplyPhase.Applying && value.OperationId is { } operation &&
            operation == state.ApplyOperationId && value.ExpectedNativeRevision > 0 && value.ExpectedPublicationId != Guid.Empty;
        if ((!initial && !applying) ||
            state.RunId != value.RunId || state.SavedRevision != value.SavedRevision ||
            !Bytes(state.SavedConfiguration).SequenceEqual(Bytes(value.Configuration)))
            throw new InvalidDataException("Preparation is not the original accepted configuration/operation.");
        cmd.CommandText = "SELECT run,instance,revision,configuration,ordinal_map,stage_template,stage_request,activate_request FROM daily_publications WHERE token=$token";
        cmd.Parameters.AddWithValue("$token", value.PublicationId.ToString("D"));
        using var row = cmd.ExecuteReader();
        var ordinals = value.Configuration.Rules.Where(r => r.Enabled).Select((r, i) => new DailyOrdinal((uint)i, r.Id, r.Action, r.UpstreamId)).ToArray();
        if (!row.Read() ||
            row.GetString(0) != value.RunId.ToString("D") || row.GetString(1) != value.InstanceId.ToString("D") ||
            row.GetInt64(2) != checked((long)value.NativeRevision) ||
            !((byte[])row[3]).SequenceEqual(Bytes(value.Configuration)) || !((byte[])row[4]).SequenceEqual(Bytes(ordinals)) ||
            !((byte[])row[5]).SequenceEqual(value.StageTemplate) || !row.IsDBNull(6) || !row.IsDBNull(7))
            throw new InvalidDataException("Original un-dispatched preparation journal differs.");
        // This read does not authorize dispatch or mark any publication active.
    }
    internal void VerifyTerminal(DailyRuntimeIdentity value, DailyRuntimeIdentity retained)
    {
        if (value != retained)
            throw new InvalidDataException("Terminal differs from original verified runtime identity.");
        VerifyPublicationEvidence(value, retained);
    }
    internal void VerifyExpectedReady(DailyRuntimeIdentity value, DailyPublishCommand command, DailyPublication candidate)
    {
        var request = command.Candidate;
        if (request.RunId != candidate.RunId ||
            request.InstanceId != candidate.InstanceId || request.PublicationId != candidate.Token ||
            request.NativeRevision != candidate.NativeRevision || request.SavedRevision != candidate.SavedRevision ||
            request.ExpectedNativeRevision != candidate.NativeRevision - 1 ||
            !Bytes(request.Configuration).SequenceEqual(Bytes(candidate.Configuration)) ||
            !request.StageTemplate.SequenceEqual(candidate.StageBytes) || value.RunId != candidate.RunId ||
            value.InstanceId != candidate.InstanceId || value.PublicationId != candidate.Token ||
            value.NativeRevision != checked((long)candidate.NativeRevision) || value.SavedRevision != candidate.SavedRevision ||
            candidate.Policy.Relay is { } relay && value.ListenerPort != relay.PortV4)
            throw new InvalidDataException("Expected publication tuple differs.");
        using var db = Open();
        Verify(db, owner);
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT body FROM daily_state WHERE id=1";
        var state = Parse<DailyRoutingState>((byte[])cmd.ExecuteScalar()!);
        ValidateState(state);
        if (request.OperationId is null ||
            state.ApplyOperationId != request.OperationId || state.RunId != candidate.RunId ||
            state.SavedRevision < candidate.SavedRevision ||
            state.SavedRevision == candidate.SavedRevision &&
            !Bytes(state.SavedConfiguration).SequenceEqual(Bytes(candidate.Configuration)) ||
            state.ApplyPhase is not (DailyApplyPhase.Applying or DailyApplyPhase.Unknown or DailyApplyPhase.Confirmed))
            throw new InvalidDataException("Expected operation changed.");
        if (state.ActivePublicationId is not null &&
            (state.ActivePublicationId != candidate.Token ||
            state.NativeRevision != value.NativeRevision || state.ActiveSavedRevision != candidate.SavedRevision ||
            !Bytes(state.ActiveConfiguration).SequenceEqual(Bytes(candidate.Configuration))))
            throw new InvalidDataException("Different current active publication.");
        VerifyExpectedRow(cmd, candidate);
    }
    internal void VerifyRejectedReady(DailyRuntimeIdentity value, DailyPublishCommand command, DailyPublication candidate, DailyRoutingState before)
    {
        var request = command.Candidate;
        if (value.RunId != before.RunId ||
            value.PublicationId != before.ActivePublicationId || value.NativeRevision != before.NativeRevision ||
            value.SavedRevision != before.ActiveSavedRevision || value.InstanceId != candidate.InstanceId ||
            value.RunId != candidate.RunId || request.RunId != candidate.RunId || request.InstanceId != candidate.InstanceId ||
            request.PublicationId != candidate.Token || request.NativeRevision != candidate.NativeRevision ||
            request.SavedRevision != candidate.SavedRevision ||
            !Bytes(request.Configuration).SequenceEqual(Bytes(candidate.Configuration)) ||
            !request.StageTemplate.SequenceEqual(candidate.StageBytes) || request.ExpectedPublicationId != value.PublicationId ||
            request.ExpectedNativeRevision != checked((ulong)value.NativeRevision) ||
            candidate.Policy.Relay is { } relay && value.ListenerPort != relay.PortV4)
            throw new InvalidDataException("Rejected prior identity differs.");
        using var db = Open();
        Verify(db, owner);
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT body FROM daily_state WHERE id=1";
        var state = Parse<DailyRoutingState>((byte[])cmd.ExecuteScalar()!);
        ValidateState(state);
        bool pending = state.State == ExperimentalRunState.Unknown && state.ApplyPhase == DailyApplyPhase.Applying && state.ActivePublicationId is null;
        bool rejected = state.State == ExperimentalRunState.Running &&
            state.ApplyPhase == DailyApplyPhase.Rejected && state.ActivePublicationId == value.PublicationId &&
            state.NativeRevision == value.NativeRevision && state.ActiveSavedRevision == value.SavedRevision &&
            Bytes(state.ActiveConfiguration).SequenceEqual(Bytes(before.ActiveConfiguration));
        if (request.OperationId is null ||
            state.ApplyOperationId != request.OperationId || state.RunId != value.RunId ||
            (!pending && !rejected) || state.SavedRevision < candidate.SavedRevision ||
            state.SavedRevision == candidate.SavedRevision &&
            !Bytes(state.SavedConfiguration).SequenceEqual(Bytes(candidate.Configuration)))
            throw new InvalidDataException("Rejected operation changed.");
        VerifyExpectedRow(cmd, candidate, false);
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT run,instance,revision,configuration,stage_request,activate_request FROM daily_publications WHERE token=$token";
        cmd.Parameters.AddWithValue("$token", value.PublicationId.ToString("D"));
        using var row = cmd.ExecuteReader();
        if (!row.Read() ||
            row.GetString(0) != value.RunId.ToString("D") || row.GetString(1) != value.InstanceId.ToString("D") ||
            row.GetInt64(2) != value.NativeRevision ||
            !((byte[])row[3]).SequenceEqual(Bytes(before.ActiveConfiguration)) || row.IsDBNull(4) ||
            row.IsDBNull(5) ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(((byte[])row[4]).AsSpan(144)) != value.ListenerPort)
            throw new InvalidDataException("Rejected prior journal differs.");
    }
    private static void VerifyExpectedRow(SqliteCommand cmd, DailyPublication p, bool requireActivate = true, IDailyAttributedRuntime? attributed = null)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT run,instance,revision,configuration,ordinal_map,stage_template,stage_request,activate_request FROM daily_publications WHERE token=$token";
        cmd.Parameters.AddWithValue("$token", p.Token.ToString("D"));
        using var row = cmd.ExecuteReader();
        if (!row.Read() ||
            row.GetString(0) != p.RunId.ToString("D") || row.GetString(1) != p.InstanceId.ToString("D") ||
            row.GetInt64(2) != checked((long)p.NativeRevision) ||
            !((byte[])row[3]).SequenceEqual(Bytes(p.Configuration)) || !((byte[])row[4]).SequenceEqual(Bytes(p.Ordinals)) ||
            !((byte[])row[5]).SequenceEqual(p.StageBytes))
            throw new InvalidDataException("Expected publication journal differs.");
        if (attributed is not null)
        {
            if (!row.IsDBNull(6) || !row.IsDBNull(7))
                throw new InvalidDataException("Attributed publication has native dispatch evidence.");
            return;
        }
        if (row.IsDBNull(6) || requireActivate && row.IsDBNull(7))
            throw new InvalidDataException("Expected dispatched journal differs.");
        var stage = (byte[])row[6];
        var activate = row.IsDBNull(7) ? null : (byte[])row[7];
        if (stage.Length != DailyDriverWire.StageBytes || activate is not null && activate.Length != 48)
            throw new InvalidDataException();
        byte[] template = p.StageBytes;
        stage.AsSpan(16, 8).CopyTo(template.AsSpan(16));
        if (!stage.SequenceEqual(template) ||
            activate is not null &&
            !activate.SequenceEqual(DailyDriverWire.Encode(new(
            DriverCommand.Activate,
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(activate.AsSpan(16)),
            p.NativeRevision - 1,
            p.NativeRevision))))
            throw new InvalidDataException("Expected native intent differs.");
    }
    internal DailyRoutingState CompleteApply(
        Guid operation,
        DailyPublication p,
        DailyRoutingState before,
        DailyPublishOutcome outcome,
        bool healthy,
        bool stopping,
        IDailyAttributedRuntime? attributed = null)
    {
        byte[] committed;
        ValidateState(before);
        if (before.State != ExperimentalRunState.Running)
            throw new InvalidDataException("Apply base is not running.");
        using (var db = Open())
        {
            Verify(db, owner);
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT body FROM daily_state WHERE id=1";
            byte[] original = (byte[])cmd.ExecuteScalar()!;
            var latest = Parse<DailyRoutingState>(original);
            ValidateState(latest);
            if (latest.RunId != p.RunId ||
                latest.ApplyOperationId != operation || latest.ApplyPhase != DailyApplyPhase.Applying ||
                latest.State != ExperimentalRunState.Unknown || latest.ActivePublicationId is not null ||
                latest.SavedRevision < p.SavedRevision ||
                latest.SavedRevision == p.SavedRevision &&
                !Bytes(latest.SavedConfiguration).SequenceEqual(Bytes(p.Configuration)) ||
                before.RunId != p.RunId || before.ActivePublicationId is null || before.NativeRevision is null ||
                p.NativeRevision != checked((ulong)before.NativeRevision + 1))
                throw new InvalidDataException("Apply result CAS lost.");
            var next = latest with
            {
                ApplyPhase = DailyApplyPhase.Unknown,
                ReasonCode = stopping ? "daily_stop_waiting_original" : outcome == DailyPublishOutcome.Observed ? "daily_fake_native_only" : "daily_publication_unknown"
            };
            if (!stopping && outcome == DailyPublishOutcome.Rejected && healthy)
            {
                VerifyExpectedRow(cmd, p, false);
                next = before with
                {
                    SavedRevision = latest.SavedRevision,
                    SavedConfiguration = latest.SavedConfiguration,
                    ApplyOperationId = operation,
                    ApplyPhase = DailyApplyPhase.Rejected,
                    ReasonCode = "daily_publication_rejected"
                };
            }
            else if (!stopping && outcome == DailyPublishOutcome.Observed && healthy)
            {
                VerifyExpectedRow(cmd, p, attributed: attributed);
                if (attributed is not null &&
                    (p.SavedRevision != checked(before.SavedRevision + 1) ||
                    !attributed.NativeGateVerified || !attributed.IsPublished(p) || !attributed.NativeGateVerified))
                    throw new InvalidDataException("Original attributed publication is not confirmed.");
                next = latest with
                {
                    State = ExperimentalRunState.Running,
                    ActiveSavedRevision = p.SavedRevision,
                    ActiveConfiguration = p.Configuration,
                    ActivePublicationId = p.Token,
                    NativeRevision = checked((long)p.NativeRevision),
                    ApplyPhase = DailyApplyPhase.Confirmed,
                    ReasonCode = "daily_publication_confirmed"
                };
            }
            ValidateState(next);
            committed = Bytes(next);
            cmd.Parameters.Clear();
            cmd.CommandText = "UPDATE daily_state SET body=$next WHERE id=1 AND body=$original";
            cmd.Parameters.AddWithValue("$next", Bytes(next));
            cmd.Parameters.AddWithValue("$original", original);
            if (cmd.ExecuteNonQuery() != 1)
                throw new InvalidDataException("Apply state CAS failed.");
            tx.Commit();
        }
        var result = Read(); // New connection after commit: do not publish an in-memory-only result.
        if (!Bytes(result).SequenceEqual(committed))
            throw new InvalidDataException("Apply readback changed.");
        return result;
    }
    private void VerifyPublicationEvidence(DailyRuntimeIdentity value, DailyRuntimeIdentity? retainedTerminal)
    {
        using var db = Open();
        Verify(db, owner);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT run,instance,revision,stage_request,activate_request,configuration FROM daily_publications WHERE token=$token";
        cmd.Parameters.AddWithValue("$token", value.PublicationId.ToString("D"));
        using var row = cmd.ExecuteReader();
        if (!row.Read() ||
            row.GetString(0) != value.RunId.ToString("D") || row.GetString(1) != value.InstanceId.ToString("D") ||
            row.GetInt64(2) != value.NativeRevision || row.IsDBNull(3) || row.IsDBNull(4))
            throw new InvalidDataException("No original dispatched publication journal.");
        byte[] stage = (byte[])row[3];
        int port = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(stage.AsSpan(144));
        if (port != 0 && port != value.ListenerPort)
            throw new InvalidDataException("Different original native listener binding.");
        var state = Read();
        if (state.RunId != value.RunId)
            throw new InvalidDataException("Original run identity lost.");
        if (state.ActivePublicationId is not null)
        {
            // A saved draft may advance while a confirmed/rejected publication remains active.
            // Never authorize another journalled token merely because its config is the draft.
            if (state.ActivePublicationId != value.PublicationId ||
                state.NativeRevision != value.NativeRevision || state.ActiveSavedRevision != value.SavedRevision ||
                !Bytes(state.ActiveConfiguration).SequenceEqual((byte[])row[5]))
                throw new InvalidDataException("Current active publication identity lost.");
        }
        else
        {
            // Only a terminal record on the original trusted worker channel may use this retained
            // identity after Stop cleared active. This is never ready/active authorization.
            if (retainedTerminal is not null && state.State == ExperimentalRunState.Unknown && value.SavedRevision > 0 && value.SavedRevision <= state.SavedRevision)
                return;
            // Preserve first readiness / no-Apply shutdown evidence. Applying/unknown Apply needs
            // an operation-bound proof not implemented here; it cannot bootstrap from saved data.
            if (state.State is not (ExperimentalRunState.Starting or ExperimentalRunState.Unknown) ||
                state.ApplyPhase != DailyApplyPhase.None || state.SavedRevision != value.SavedRevision ||
                !Bytes(state.SavedConfiguration).SequenceEqual((byte[])row[5]))
                throw new InvalidDataException("Original accepted saved identity lost.");
        }
    }
    internal static void ValidateState(DailyRoutingState s)
    {
        bool active = s.ActiveConfiguration is not null || s.ActivePublicationId is not null || s.ActiveSavedRevision is not null || s.NativeRevision is not null;
        if (!Enum.IsDefined(s.State) ||
            !Enum.IsDefined(s.ApplyPhase) || s.SavedRevision < 0 ||
            (s.SavedRevision == 0) != (s.SavedConfiguration is null) ||
            s.SavedConfiguration is not null &&
            DailyRoutingValidation.Validate(s.SavedConfiguration).Count != 0 ||
            s.RunId == Guid.Empty || s.ActivePublicationId == Guid.Empty || s.ApplyOperationId == Guid.Empty ||
            s.ReasonCode?.Length > 128)
            throw new InvalidDataException("Invalid daily state.");
        if (active &&
            (s.RunId is null ||
            s.ActiveConfiguration is null || s.ActivePublicationId is null || s.ActiveSavedRevision is null or < 1 ||
            s.ActiveSavedRevision > s.SavedRevision || s.NativeRevision is null or < 1 ||
            DailyRoutingValidation.Validate(s.ActiveConfiguration).Count != 0))
            throw new InvalidDataException("Partial active identity.");
        if (s.State == ExperimentalRunState.Running && !active ||
            (s.State is ExperimentalRunState.Idle or ExperimentalRunState.Stopped or ExperimentalRunState.Unavailable or ExperimentalRunState.Unknown) && active ||
            s.ApplyPhase != DailyApplyPhase.None && s.ApplyOperationId is null ||
            s.ApplyPhase == DailyApplyPhase.None && s.ApplyOperationId is not null ||
            (s.ApplyPhase is DailyApplyPhase.Confirmed or DailyApplyPhase.Rejected) && (!active || s.State != ExperimentalRunState.Running) ||
            s.ApplyPhase == DailyApplyPhase.Unknown && active ||
            s.ApplyPhase == DailyApplyPhase.Applying && s.State != ExperimentalRunState.Unknown ||
            s.State == ExperimentalRunState.Starting && s.RunId is null)
            throw new InvalidDataException("Inconsistent daily phase/state.");
    }
}
