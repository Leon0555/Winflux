using System.Security.Cryptography;
using System.Text;
using AppRoute.Contracts;
using Microsoft.Data.Sqlite;

namespace AppRoute.Service;

internal sealed record DailyClosedConfigurationReadback(Guid RunId, long SavedRevision, string ConfigurationSha256, string DatabaseSha256);
internal static class QuiescenceRuntimeReader
{
    // Internal seam: caller must bind the run to trusted normal-Stop evidence and verify protected paths.
    internal static DailyClosedConfigurationReadback ReadDailyConfiguration(
        string runtime,
        string owner,
        Guid confirmedStoppedRun,
        Action<string, bool> verify,
        QuiescenceTrace? trace = null)
    {
        if (confirmedStoppedRun == Guid.Empty)
            throw new InvalidDataException("Confirmed stopped run required.");
        var result = ReadCore(runtime, owner, verify, trace, true, confirmedStoppedRun);
        var state = result.Daily!;
        return new(
            confirmedStoppedRun,
            state.SavedRevision,
            Convert.ToHexString(SHA256.HashData(DailyStore.Bytes(state.SavedConfiguration))),
            result.Evidence.Files.Single().Sha256);
    }
    // The callback is the filesystem trust seam. Native mode supplies protected-ACL/reparse checks;
    // tests supply project-local paths. Never instantiate ExperimentalBrokerStore here.
    internal static QuiescenceRuntimeEvidence Read(string runtime, string owner, Action<string, bool> verify, QuiescenceTrace? trace = null, bool daily = false)
        => ReadCore(runtime, owner, verify, trace, daily, null).Evidence;
    private static (QuiescenceRuntimeEvidence Evidence, DailyRoutingState? Daily) ReadCore(
        string runtime,
        string owner,
        Action<string, bool> verify,
        QuiescenceTrace? trace,
        bool daily,
        Guid? confirmedStoppedRun)
    {
        string path = Path.Combine(runtime, "experiment.db");
        string[] files = QuiescenceTrace.Call(trace, QuiescencePhase.RuntimeInventory, () =>
        {
            if (!Directory.Exists(runtime))
                throw new DirectoryNotFoundException();
            verify(runtime, true);
            if (Directory.EnumerateDirectories(runtime).Any())
                throw new InvalidDataException("Unexpected runtime directory.");
            string[] found = Directory.EnumerateFiles(runtime).ToArray();
            if (found.Length != 1 || !string.Equals(found[0], path, StringComparison.Ordinal))
                throw new InvalidDataException("Runtime must contain only closed experiment.db.");
            return found;
        });
        QuiescenceTrace.Call(trace, QuiescencePhase.RuntimeFileAcl, () => verify(path, false));
        // A held Windows read handle denies concurrent writes/deletion, including already-open
        // writable handles. SQLite below opens a separate read-only handle; no recovery/journaling.
        using var guard = QuiescenceTrace.Own(trace, QuiescencePhase.DbGuardOpen, QuiescencePhase.DbGuardDispose,
            () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        QuiescenceTrace.Call(trace, QuiescencePhase.DbHeader, () =>
        {
            if (guard.Value.Length is < 100 or > 67108864)
                throw new InvalidDataException("Database length bound.");
            byte[] header = new byte[100];
            guard.Value.ReadExactly(header);
            if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8) || header[18] != 1 || header[19] != 1)
                throw new InvalidDataException("Only rollback-journal SQLite format accepted; WAL/recovery is refused.");
        });
        if (!daily)
            QuiescenceTrace.Call(trace, QuiescencePhase.RuntimeFormat, () => ExperimentalBrokerStore.VerifyCurrentFormatReadOnly(path, trace));
        string connection = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString();
        string persistedState;
        DailyRoutingState? dailyState = null;
        using (var db = QuiescenceTrace.Own(trace, QuiescencePhase.StateConnectionCreate, QuiescencePhase.StateDispose, () => new SqliteConnection(connection)))
        {
            QuiescenceTrace.Call(trace, QuiescencePhase.StateReadOnlyOpen, db.Value.Open);
            using var cmd = db.Value.CreateCommand();
            cmd.CommandTimeout = 1;
            cmd.CommandText = "SELECT sid FROM install_owner WHERE id=1";
            QuiescenceTrace.Call(trace, QuiescencePhase.OwnerSelect, () =>
            {
                if (cmd.ExecuteScalar() is not string savedOwner || savedOwner != owner)
                    throw new InvalidDataException("Installation owner mismatch or absent.");
            });
            if (daily)
            {
                cmd.CommandText = "SELECT protocol_major,protocol_minor,configuration_schema FROM experimental_format WHERE id=1";
                using (var format = cmd.ExecuteReader())
                {
                    if (!format.Read() || format.GetInt32(0) != 3 || format.GetInt32(1) != 0 || format.GetInt32(2) != 3 || format.Read())
                        throw new InvalidDataException("Exact v3 format required.");
                }
                cmd.CommandText = "SELECT body FROM daily_state WHERE id=1";
                var current = DailyStore.Parse<DailyRoutingState>((byte[])cmd.ExecuteScalar()!);
                DailyStore.ValidateState(current);
                if (current.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped))
                    throw new InvalidDataException("Daily state is not stopped.");
                if (confirmedStoppedRun is { } run &&
                    (current.State != ExperimentalRunState.Stopped ||
                    current.RunId != run || current.ReasonCode != "daily_stopped" || current.SavedRevision < 1 ||
                    current.SavedConfiguration is null))
                    throw new InvalidDataException("Closed configuration differs from confirmed stopped run.");
                dailyState = current;
                persistedState = current.State.ToString();
                goto StateRead;
            }
            cmd.CommandText = "SELECT state FROM experiment WHERE id=1";
            string json = QuiescenceTrace.Call(
                trace,
                QuiescencePhase.StateSelect,
                () => cmd.ExecuteScalar() is string text ? text : throw new InvalidDataException("Persisted experiment missing."));
            var state = QuiescenceTrace.Call(trace, QuiescencePhase.StateParse, () =>
            {
                var parsed = ExperimentalProtocol.Parse<ExperimentalState>(Encoding.UTF8.GetBytes(json));
                if (ExperimentalValidation.ValidateState(parsed).Count != 0 || parsed.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped))
                    throw new InvalidDataException("Persisted state not confirmed Idle/Stopped under current schema.");
                return parsed;
            });
            persistedState = state.State.ToString();
        StateRead:
            ;
        }
        string hash = QuiescenceTrace.Call(trace, QuiescencePhase.DbHash, () =>
        {
            guard.Value.Position = 0;
            return Convert.ToHexString(SHA256.HashData(guard.Value));
        });
        QuiescenceTrace.Call(trace, QuiescencePhase.FinalRevalidation, () =>
        {
            if (Directory.EnumerateDirectories(runtime).Any() || !Directory.EnumerateFiles(runtime).SequenceEqual(files))
                throw new InvalidDataException("Runtime inventory changed.");
            verify(runtime, true);
            verify(path, false);
        });
        return (new(persistedState, [new("runtime/experiment.db", hash, guard.Value.Length)], ["runtime"]), dailyState);
    }
}
