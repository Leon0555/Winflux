using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;
using Microsoft.Data.Sqlite;

internal static class ExperimentalQuiescenceChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool value, string label) { if (!value) throw new Exception("FAILED: " + label); passed++; Console.WriteLine("PASS " + label); }
        void Refuse(Action action, string label)
        { bool refused = false; try { action(); } catch (Exception e) when (e is InvalidDataException or IOException or JsonException or SqliteException or UnauthorizedAccessException) { refused = true; } Check(refused, label); }
        Guid nonce = Guid.NewGuid(); string[] args = [ExperimentalQuiescence.Mode, nonce.ToString("D")];
        var probe = new FakeProbe();
        var output = new StringWriter(); var error = new StringWriter();
        Check(await ExperimentalQuiescence.RunAsync(args, probe, output, error) == 0 && error.ToString() == "", "complete fake evidence yields one stdout receipt and zero exit");
        var receipt = ExperimentalQuiescence.ParseReceipt(Encoding.UTF8.GetBytes(output.ToString()));
        Check(receipt.RequestId == nonce && receipt.Schema == ExperimentalQuiescence.Schema && receipt.WorkerState == "Absent" && receipt.RuntimeFiles[0].Path == "runtime/experiment.db", "receipt binds nonce/schema/stopped states and exact runtime paths");
        using (var json = JsonDocument.Parse(output.ToString())) Check(json.RootElement.TryGetProperty("ResultKnown", out _) && !json.RootElement.TryGetProperty("resultKnown", out _) && json.RootElement.GetProperty("DeviceEndpointAbsent").GetBoolean() && !json.RootElement.TryGetProperty("DeviceAbsent", out _), "PascalCase receipt requires DeviceEndpointAbsent, not a kernel-object absence claim");
        string good = output.ToString().Trim();
        foreach (string bad in new[] { good.Replace("\"ResultKnown\":true", "\"ResultKnown\":false"), good.Replace("\"DeviceEndpointAbsent\":true", "\"DeviceEndpointAbsent\":false"), good.Replace("\"DeviceEndpointAbsent\":true,", ""), good.Replace("\"DeviceEndpointAbsent\":", "\"DeviceAbsent\":"), good.Replace("\"WorkerState\":\"Absent\"", "\"WorkerState\":\"Stopped\""), good.Replace("\"Schema\":", "\"schema\":"), good[..^1] + ",\"Unknown\":true}", good.Replace("\"Schema\":", "\"Schema\":\"duplicate\",\"Schema\":") })
            Refuse(() => ExperimentalQuiescence.ParseReceipt(Encoding.UTF8.GetBytes(bad)), "strict receipt rejects false/mismatched/unknown/case/duplicate fields");
        foreach (string[] bad in new string[][] { [], [ExperimentalQuiescence.Mode], [ExperimentalQuiescence.Mode, Guid.Empty.ToString()], [ExperimentalQuiescence.Mode, nonce.ToString("N")], [ExperimentalQuiescence.Mode, nonce.ToString(), "--extra"], [ExperimentalQuiescence.Mode, "bad"] })
        {
            var unused = new FakeProbe(); var sink = new StringWriter();
            Check(await ExperimentalQuiescence.RunAsync(bad, unused, sink, new StringWriter()) == 2 && unused.Calls == 0 && sink.ToString() == "", "invalid nonce/extra args refuse before any probe");
        }
        var ok = probe.Native;
        foreach (var bad in new[]
        {
            ok with { BrokerState = 4 }, ok with { DriverState = 3 }, ok with { ConfigurationsMatch = false },
            ok with { ProcessSnapshotComplete = false }, ok with { OtherFixedImageProcessPresent = true }, ok with { AmbiguousProcess = true },
            ok with { WorkerMutexAbsent = false }, ok with { EndpointQueryError = 5 }, ok with { EndpointQueryError = 3 }, ok with { EndpointQueryError = 0 },
            ok with { ProviderResult = 0x80320008 }, ok with { SublayerResult = 0x80320005 }, ok with { CalloutResults = [0x80320001, 0x80320001, 0x80320001] },
            ok with { CalloutResults = [0x80320001, 0x80320001, 5, 0x80320001] }
        })
        {
            var badProbe = new FakeProbe { Native = bad }; var sink = new StringWriter();
            Check(await ExperimentalQuiescence.RunAsync(args, badProbe, sink, new StringWriter()) == 1 && sink.ToString() == "", "incomplete native absence never produces success receipt");
        }
        foreach (var bad in new[] { probe.Runtime with { PersistedState = "Unknown" }, probe.Runtime with { Files = [] }, probe.Runtime with { Directories = ["runtime", "runtime/foreign"] }, probe.Runtime with { Files = [new("runtime/experiment.db-wal", new string('A',64), 100)] } })
            Refuse(() => ExperimentalQuiescence.Observe(nonce, new FakeProbe { Runtime = bad }), "runtime evidence refuses Unknown/missing-store/foreign paths");
        var blocked = new FakeProbe { Block = true }; var timedOutput = new StringWriter(); var timedError = new NoticeWriter();
        Task<int> pending = ExperimentalQuiescence.RunAsync(args, blocked, timedOutput, timedError, TimeSpan.FromMilliseconds(50));
        try
        {
            await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); await timedError.Timeout.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Check(!pending.IsCompleted && timedOutput.ToString() == "", "observer timeout retains original fake call and cannot emit success");
        }
        finally { blocked.Release.Set(); }
        Check(await pending == 1 && timedOutput.ToString() == "", "late successful evidence after timeout remains refused without retry");

        string root = Path.GetFullPath(Path.Combine("tests", "AppRoute.Service.Tests", ".scratch", "quiescence-" + Guid.NewGuid())); Directory.CreateDirectory(root);
        const string owner = "S-1-5-21-101-202-303-1001";
        try
        {
            string missing = Path.Combine(root, "missing");
            Refuse(() => QuiescenceRuntimeReader.Read(missing, owner, (_, _) => { }), "missing runtime refused without creation"); Check(!Directory.Exists(missing), "observer never creates missing directory");
            string runtime = Path.Combine(root, "runtime"); Directory.CreateDirectory(runtime);
            Refuse(() => QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }), "empty/no-store runtime not synthesized as Idle"); Check(!File.Exists(Path.Combine(runtime, "experiment.db")), "observer never initializes a missing database");
            foreach (var state in new[] { ExperimentalRunState.Idle, ExperimentalRunState.Stopped })
            {
                CreateStore(runtime, owner, new ExperimentalState { State = state, SavedRevision = 0 });
                string db = Path.Combine(runtime, "experiment.db"); byte[] original = File.ReadAllBytes(db); var written = File.GetLastWriteTimeUtc(db);
                var stageTrace = new QuiescenceTrace(nonce);
                var observed = QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }, stageTrace);
                using (var stages = JsonDocument.Parse(stageTrace.Snapshot(QuiescenceSnapshotPoint.OriginalReturned)))
                {
                    var ended = stages.RootElement.GetProperty("Events").EnumerateArray().Where(e => e.GetProperty("Event").GetString() == "End")
                        .Select(e => e.GetProperty("Phase").GetString()).ToHashSet();
                    Check(new[] { "FormatReadOnlyOpen", "FormatSelect", "FormatDispose", "StateReadOnlyOpen", "OwnerSelect", "StateSelect", "StateParse", "StateDispose", "DbHash", "FinalRevalidation", "DbGuardDispose" }.All(ended.Contains),
                        "actual local readonly runtime path records both separate SQLite lifetimes and final checks");
                    Check(stages.RootElement.GetProperty("ActivePhase").GetString() == "None" && !stages.RootElement.GetProperty("Events").EnumerateArray().Any(e => e.GetProperty("Event").GetString() == "Fail"),
                        "actual readonly runtime scopes complete without changing verification outcome");
                }
                Check(observed.PersistedState == state.ToString() && observed.Files[0].Length == original.Length && observed.Files[0].Sha256 == Convert.ToHexString(SHA256.HashData(original)), "project-local SQLite read-only state/hash/length verified");
                Check(File.ReadAllBytes(db).SequenceEqual(original) && File.GetLastWriteTimeUtc(db) == written && Directory.EnumerateFiles(runtime).Count() == 1, "read-only inspection writes no DB/journal/WAL/SHM");
                Refuse(() => QuiescenceRuntimeReader.Read(runtime, "S-1-5-21-9-9-9-1001", (_, _) => { }), "original installation owner mismatch refused");
                Refuse(() => QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => throw new UnauthorizedAccessException()), "filesystem/ACL uncertainty refused without native test writes");
            }
            foreach (bool missingFormat in new[] { true, false })
            {
                CreateStore(runtime, owner, new ExperimentalState { State = ExperimentalRunState.Idle, SavedRevision = 0 });
                string oldPath = Path.Combine(runtime, "experiment.db");
                using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = oldPath, Pooling = false }.ToString()))
                {
                    db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = missingFormat ? "DROP TABLE experimental_format" : "UPDATE experimental_format SET protocol_major=1,configuration_schema=1"; cmd.ExecuteNonQuery();
                }
                byte[] before = File.ReadAllBytes(oldPath);
                Refuse(() => QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }), "old experiment store cannot produce a v2 quiescence receipt");
                Check(File.ReadAllBytes(oldPath).SequenceEqual(before) && Directory.GetFiles(runtime).Length == 1, "old store receipt refusal changes no database bytes or sidecars");
            }
            foreach (var state in new[] { ExperimentalRunState.Unknown, ExperimentalRunState.Starting, ExperimentalRunState.Running, ExperimentalRunState.Stopping, ExperimentalRunState.Faulted })
            {
                CreateStore(runtime, owner, new ExperimentalState { State = state, SavedRevision = 0 });
                Refuse(() => QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }), "nonquiescent or invalid persisted state refused");
            }
            var configuration = new ExperimentalConfiguration
            {
                SchemaVersion = ExperimentalProtocol.SchemaVersion, Proxy = new() { Kind = ExperimentalProxyKind.Socks5, Ipv4 = "127.0.0.1", Port = 1080 },
                Rules = [new() { Executable = @"C:\Fixtures\a.exe", Action = ExperimentalAction.Proxy }],
                Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true }
            };
            var saved = new ExperimentalState { State = ExperimentalRunState.Stopped, SavedRevision = 1, SavedConfiguration = configuration, RunId = Guid.NewGuid(), AppliedSavedRevision = 1, ObservedNativeRevision = 1 };
            CreateStore(runtime, owner, saved);
            Check(QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }).PersistedState == "Stopped", "current A5 schema/kind and valid stopped history accepted read-only");
            CreateStore(runtime, owner, saved with { SavedConfiguration = configuration with { SchemaVersion = ExperimentalProtocol.SchemaVersion - 1 } });
            Refuse(() => QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }), "older saved schema refused without migration");
            CreateStore(runtime, owner, saved);
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(runtime, "experiment.db"), Pooling = false }.ToString()))
            {
                db.Open(); using var sql = db.CreateCommand(); sql.CommandText = "UPDATE experiment SET state=$state";
                sql.Parameters.AddWithValue("$state", JsonSerializer.Serialize(saved, ExperimentalProtocol.CreateJsonOptions()).Replace("\"kind\":\"Socks5\",", "")); sql.ExecuteNonQuery();
            }
            Refuse(() => QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }), "missing required proxy kind refused rather than reinterpreted");
            CreateStore(runtime, owner, new ExperimentalState { State = ExperimentalRunState.Idle, SavedRevision = 0 });
            foreach (string name in new[] { "experiment.db-journal", "experiment.db-wal", "experiment.db-shm", "run-00000000.json", "foreign.txt" })
            {
                string file = Path.Combine(runtime, name); File.WriteAllText(file, "test");
                Refuse(() => QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }), "sidecar/run/foreign file prevents receipt inventory"); File.Delete(file);
            }
            Directory.CreateDirectory(Path.Combine(runtime, "foreign")); Refuse(() => QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }), "foreign runtime subdirectory refused"); Directory.Delete(Path.Combine(runtime, "foreign"));
            string path = Path.Combine(runtime, "experiment.db"); using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None)) { file.Position = 18; file.Write([2,2]); }
            Refuse(() => QuiescenceRuntimeReader.Read(runtime, owner, (_, _) => { }), "WAL database header refused before SQLite open/recovery");
            Console.WriteLine($"ALL {passed} QUIESCENCE CHECKS PASSED; native/SCM/process/device/WFP probes are fakes; SQLite/files are project-local only.");
            return passed;
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CreateStore(string runtime, string owner, ExperimentalState state)
    {
        string path = Path.Combine(runtime, "experiment.db"); if (File.Exists(path)) File.Delete(path);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); db.Open();
        using var cmd = db.CreateCommand(); cmd.CommandText = "CREATE TABLE install_owner(id INTEGER PRIMARY KEY,sid TEXT); CREATE TABLE experiment(id INTEGER PRIMARY KEY,state TEXT); INSERT INTO install_owner VALUES(1,$sid); INSERT INTO experiment VALUES(1,$state);";
        cmd.Parameters.AddWithValue("$sid", owner); cmd.Parameters.AddWithValue("$state", JsonSerializer.Serialize(state, ExperimentalProtocol.CreateJsonOptions())); cmd.ExecuteNonQuery();
        cmd.CommandText = "CREATE TABLE experimental_format(id INTEGER PRIMARY KEY,protocol_major INTEGER,protocol_minor INTEGER,configuration_schema INTEGER); INSERT INTO experimental_format VALUES(1,$major,$minor,$schema)"; cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$major", ExperimentalProtocol.Major); cmd.Parameters.AddWithValue("$minor", ExperimentalProtocol.Minor); cmd.Parameters.AddWithValue("$schema", ExperimentalProtocol.SchemaVersion); cmd.ExecuteNonQuery();
    }
    private sealed class FakeProbe : IQuiescenceProbe
    {
        public int Calls; public bool Block;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); public ManualResetEventSlim Release { get; } = new();
        public QuiescenceNativeEvidence Native { get; init; } = new(1,1,true,true,false,false,true,2,0x80320005,0x80320007,[0x80320001,0x80320001,0x80320001,0x80320001]);
        public QuiescenceRuntimeEvidence Runtime { get; init; } = new("Idle", [new("runtime/experiment.db", new string('A',64),4096)], ["runtime"]);
        public QuiescenceInstallation VerifyInstallationReadOnly() { Calls++; string root = BrokerInstallation.ExpectedRoot; return new("S-1-5-21-101-202-303-1001", root, Path.Combine(root,"AppRoute.Service.exe"), Path.Combine(root,"driver","AppRoute.sys"), @"Global\AppRoute.Experimental.Worker.S-1-5-21-101-202-303-1001", new string('A',64),new string('B',64)); }
        public QuiescenceNativeEvidence ObserveNative(QuiescenceInstallation install) { Entered.TrySetResult(); if (Block) Release.Wait(); return Native; }
        public QuiescenceRuntimeEvidence ObserveRuntimeReadOnly(QuiescenceInstallation install) => Runtime;
    }
    private sealed class NoticeWriter : StringWriter
    {
        internal TaskCompletionSource Timeout { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? value) { base.WriteLine(value); if (value?.Contains("timed out", StringComparison.Ordinal) == true) Timeout.TrySetResult(); }
    }
}
