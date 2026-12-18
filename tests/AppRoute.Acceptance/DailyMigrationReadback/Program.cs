using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using Microsoft.Data.Sqlite;

// Offline evidence comparison only. No migration, service control or writable SQLite connection.
try
{
    if (args.Length == 9 && args[0] == "--v3-written")
    {
        if (!IsHash(args[2]) || string.IsNullOrWhiteSpace(args[3]) || !IsHash(args[4]) || string.IsNullOrWhiteSpace(args[5]) || !IsHash(args[6]) || !IsHash(args[7]) || !long.TryParse(args[8], out long minimumRevision) || minimumRevision < 0)
            throw new ArgumentException("Expected --v3-written db sha256 owner-SID source-sha256 install-root marker-sha256 manifest-sha256 minimum-revision");
        string path = Path.GetFullPath(args[1]); using var guard = OpenClosed(path, args[2]);
        var (state, writtenSource, identity) = ReadWritten(path, args[3]);
        if (!writtenSource.Equals(args[4], StringComparison.OrdinalIgnoreCase) || identity.OwnerSid != args[3] || identity.InstallRoot != args[5] || !identity.InstallMarkerSha256.Equals(args[6], StringComparison.OrdinalIgnoreCase) || !identity.ManifestSha256.Equals(args[7], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Migration source or installation identity mismatch");
        if (state.State != ExperimentalRunState.Stopped || state.SavedRevision < minimumRevision) throw new InvalidDataException("Stopped state or minimum revision mismatch");
        if (!Hash(guard).Equals(args[2], StringComparison.OrdinalIgnoreCase)) throw new IOException("Evidence bytes changed while reading");
        Console.WriteLine(JsonSerializer.Serialize(new { schema="Winflux.Qa.V3WrittenClosedReadback.v1", databaseSha256=args[2].ToLowerInvariant(), sourceSha256=writtenSource.ToLowerInvariant(), migrationIdentity=identity, state=state.State.ToString(), savedRevision=state.SavedRevision, savedConfiguration=state.SavedConfiguration, liveSystemVerified=false }, DailyRoutingProtocol.CreateJsonOptions()));
        return 0;
    }
    if (args.Length == 4 && args[0] == "--v2")
    {
        if (!IsHash(args[2]) || string.IsNullOrWhiteSpace(args[3])) throw new ArgumentException("Expected --v2 db trusted-sha256 owner-SID");
        string path = Path.GetFullPath(args[1]); using var guard = OpenClosed(path, args[2]);
        var state = ReadOld(path, args[3]);
        if (!Hash(guard).Equals(args[2], StringComparison.OrdinalIgnoreCase)) throw new IOException("Evidence bytes changed while reading");
        Console.WriteLine(JsonSerializer.Serialize(new { schema="Winflux.Qa.V2ClosedReadback.v1", databaseSha256=args[2].ToLowerInvariant(), ownerSid=args[3], state=state.State.ToString(), savedRevision=state.SavedRevision, savedConfiguration=state.SavedConfiguration, liveSystemVerified=false }, ExperimentalProtocol.CreateJsonOptions()));
        return 0;
    }
    if (args.Length != 5 || !IsHash(args[1]) || !IsHash(args[3])) throw new ArgumentException("Expected --v2 db sha256 owner-SID OR v2-db v2-sha256 v3-db v3-sha256 owner-SID");
    string oldPath = Path.GetFullPath(args[0]), newPath = Path.GetFullPath(args[2]);
    if (oldPath.Equals(newPath, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Databases must be separate evidence files");
    using var oldGuard = OpenClosed(oldPath, args[1]); using var newGuard = OpenClosed(newPath, args[3]);
    var old = ReadOld(oldPath, args[4]); var (current, source) = ReadNew(newPath, args[4]);
    if (!source.Equals(args[1], StringComparison.OrdinalIgnoreCase) || current.State != ExperimentalRunState.Stopped || current.SavedRevision != old.SavedRevision) throw new InvalidDataException("Source hash, revision or stopped state mismatch");
    var prior = old.SavedConfiguration; var next = current.SavedConfiguration;
    if ((prior is null) != (next is null)) throw new InvalidDataException("Configuration null mismatch");
    if (prior is not null && next is not null)
    {
        if (next.Upstreams.Count != 1 || next.Rules.Count != prior.Rules.Count || next.Upstreams[0].Kind != prior.Proxy.Kind || next.Upstreams[0].Ipv4 != prior.Proxy.Ipv4 || next.Upstreams[0].Port != prior.Proxy.Port || next.Acknowledge != prior.Acknowledge) throw new InvalidDataException("Upstream or acknowledgments mismatch");
        for (int i = 0; i < prior.Rules.Count; i++)
        {
            var a = prior.Rules[i]; var b = next.Rules[i];
            if (a.Executable != b.Executable || a.Action != b.Action || !b.Enabled || (a.Action == ExperimentalAction.Proxy ? b.UpstreamId != next.Upstreams[0].Id : b.UpstreamId is not null)) throw new InvalidDataException("Rule order, action or reference mismatch");
        }
    }
    if (!Hash(oldGuard).Equals(args[1], StringComparison.OrdinalIgnoreCase) || !Hash(newGuard).Equals(args[3], StringComparison.OrdinalIgnoreCase)) throw new IOException("Evidence bytes changed while reading");
    Console.WriteLine(JsonSerializer.Serialize(new { schema="Winflux.Qa.OfflineMigrationReadback.v1", sourceSha256=args[1].ToLowerInvariant(), migratedSha256=args[3].ToLowerInvariant(), ownerSid=args[4], savedRevision=current.SavedRevision, sourceState=old.State.ToString(), migratedState=current.State.ToString(), savedConfiguration=current.SavedConfiguration, mappingMatches=true, liveSystemVerified=false }, DailyRoutingProtocol.CreateJsonOptions()));
    return 0;
}
catch (Exception e) { Console.Error.WriteLine("Offline comparison rejected: " + e.Message); return 1; }

static bool IsHash(string s) => s.Length == 64 && s.All(Uri.IsHexDigit);
static string Hash(FileStream f) { f.Position=0; return Convert.ToHexString(SHA256.HashData(f)); }
static FileStream OpenClosed(string p, string expected)
{
    foreach (string suffix in new[] { "-journal", "-wal", "-shm" }) if (File.Exists(p+suffix)) throw new InvalidDataException("SQLite sidecar exists");
    var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read);
    try { byte[] h=new byte[20]; f.ReadExactly(h); if (!h.AsSpan(0,16).SequenceEqual("SQLite format 3\0"u8) || h[18]!=1 || h[19]!=1 || !Hash(f).Equals(expected,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Closed header or trusted digest mismatch"); return f; }
    catch { f.Dispose(); throw; }
}
static SqliteConnection OpenReadOnly(string path) { var db=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false }.ToString());db.Open();return db; }
static void CheckFormat(SqliteConnection db, int major, string owner)
{
    using var cmd=db.CreateCommand();cmd.CommandText="SELECT protocol_major,protocol_minor,configuration_schema FROM experimental_format WHERE id=1";using(var r=cmd.ExecuteReader()){if(!r.Read() || r.GetInt32(0)!=major || r.GetInt32(1)!=0 || r.GetInt32(2)!=major || r.Read()) throw new InvalidDataException("Format mismatch");}
    cmd.CommandText="SELECT sid FROM install_owner WHERE id=1";if(cmd.ExecuteScalar() is not string sid || sid!=owner) throw new InvalidDataException("Owner mismatch");
}
static ExperimentalState ReadOld(string path,string owner)
{
    using var db=OpenReadOnly(path);CheckFormat(db,2,owner);using var cmd=db.CreateCommand();cmd.CommandText="SELECT state FROM experiment WHERE id=1";
    var state=ExperimentalProtocol.Parse<ExperimentalState>(Encoding.UTF8.GetBytes(cmd.ExecuteScalar() as string ?? throw new InvalidDataException("Old state absent")));
    if(ExperimentalValidation.ValidateState(state).Count!=0 || state.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped)) throw new InvalidDataException("Old state not closed/stopped");return state;
}
static (DailyRoutingState,string) ReadNew(string path,string owner)
{
    using var db=OpenReadOnly(path);CheckFormat(db,3,owner);using var cmd=db.CreateCommand();cmd.CommandText="SELECT body FROM daily_state WHERE id=1";
    var state=DailyRoutingProtocol.Parse<DailyRoutingState>((byte[])(cmd.ExecuteScalar() ?? throw new InvalidDataException("New state absent")));if(DailyRoutingValidation.ValidateState(state).Count!=0) throw new InvalidDataException("Invalid v3 state");
    cmd.CommandText="SELECT source_sha256 FROM daily_migration WHERE id=1";return(state,cmd.ExecuteScalar() as string ?? throw new InvalidDataException("Migration source missing"));
}

static (DailyRoutingState,string,MigrationIdentity) ReadWritten(string path,string owner)
{
    var (state,source)=ReadNew(path,owner);
    using var db=OpenReadOnly(path); using var cmd=db.CreateCommand();
    cmd.CommandText="SELECT body FROM daily_migration_identity WHERE id=1";
    var bytes=cmd.ExecuteScalar() as byte[] ?? throw new InvalidDataException("Migration identity missing");
    if(bytes.Length is 0 or > 65536) throw new InvalidDataException("Migration identity size");
    using var document=JsonDocument.Parse(bytes); var root=document.RootElement;
    if(root.ValueKind!=JsonValueKind.Object) throw new InvalidDataException("Migration identity shape");
    var names=root.EnumerateObject().Select(p=>p.Name).ToArray();
    if(names.Length!=4 || names.Distinct(StringComparer.Ordinal).Count()!=4 || !new[]{"ownerSid","installRoot","installMarkerSha256","manifestSha256"}.All(names.Contains)) throw new InvalidDataException("Migration identity fields");
    var identity=root.Deserialize<MigrationIdentity>(ExperimentalProtocol.CreateJsonOptions()) ?? throw new InvalidDataException("Migration identity missing");
    if(string.IsNullOrWhiteSpace(identity.OwnerSid) || string.IsNullOrWhiteSpace(identity.InstallRoot) || identity.InstallMarkerSha256 is null || identity.ManifestSha256 is null || !IsHash(identity.InstallMarkerSha256) || !IsHash(identity.ManifestSha256) || !IsHash(source)) throw new InvalidDataException("Invalid migration identity");
    return(state,source,identity);
}

internal sealed record MigrationIdentity(string OwnerSid,string InstallRoot,string InstallMarkerSha256,string ManifestSha256);
