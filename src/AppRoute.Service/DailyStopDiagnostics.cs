using System.ComponentModel;
using System.Diagnostics.Tracing;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppRoute.Service;

internal enum DailyStopPhase
{
    Run, StopSend, WorkerFrameRead, WorkerFrameValidation, WorkerTerminal, WorkerUnknown, WorkerObserve,
    WorkerInputClose, WorkerProcessExit, WorkerStderr, WorkerPumpExit, WorkerPumpResult, WorkerCompletion,
    WorkerConfirmedExit, WorkerDispose, IntentDelete, ProcessDispose, InputLockDispose,
    DriverUnload, DriverOwnership, DriverConfig, DriverState, DriverStop, DriverWait, ReleaseProbe,
    ReleaseValidation, LatchedFailure, CompletionResult, StopAcceptedPersist, UnknownPersist, StoppedPersist
}
internal enum DailyStopResult
{
    Begin, End, Fail, Observed, Yes, No
}
internal enum DailyStopSignalKind
{
    FirstFailure = 1, PersistedState = 2, PersistenceFailure = 3
}
// Fixed 80-byte ETW user payload: Guid + Int64 + fourteen Int32 values, no strings/JSON.
internal sealed record DailyStopSignal(Guid RunId, long Sequence, int Kind, int Phase, int Result,
    int FirstPhase, int FirstResult, int FirstError, int HResult, int NativeCode, int FirstProbe,
    int Seen, int Passed, int RawExit, int PumpExit, int Flags);
internal sealed record DailyStopEntry(long Sequence, long Ticks, DailyStopPhase Phase, DailyStopResult Result,
    QuiescencePhase? Probe = null, QuiescenceTraceEvent? ProbeEvent = null, QuiescenceErrorKind Error = QuiescenceErrorKind.None,
    int HResult = 0, int? Code = null, Guid? ObservedRun = null, Guid? Instance = null, Guid? Publication = null,
    long? NativeRevision = null, long? SavedRevision = null, int? ListenerPort = null, int? Flags = null,
    QuiescenceProcessApi? ProcessApi = null, QuiescenceProcessRole? ProcessRole = null, uint? ProcessId = null,
    QuiescenceProcessWait? ProcessWait = null, uint? ProcessWaitResult = null, int? ProcessWaitError = null);

// Fixed fields only. Stop paths never serialize or call a collector. Overflow preserves the first
// failure separately. This is diagnostic evidence, never readiness/cleanup authorization.
internal sealed class DailyStopTrace
{
    internal const int Capacity = 32, MaximumSnapshotBytes = 24000;
    private readonly object sync = new();
    private readonly Queue<DailyStopEntry> entries = new();
    private readonly Dictionary<DailyStopPhase, DailyStopEntry> milestones = new();
    private readonly Dictionary<QuiescencePhase, DailyStopEntry> probes = new();
    private readonly Action<DailyStopTrace>? publish;
    private readonly IQuiescenceClock clock;
    private readonly Action<DailyStopSignal>? signal;
    private readonly long origin;
    private long sequence;
    private int dropped, droppedSnapshots, snapshotErrors;
    private DailyStopEntry? firstFailure;
    private int seen, passed, rawExit, pumpExit, exitFlags, signalsEmitted;
    internal Guid RunId
    {
        get;
    }
    internal DailyStopTrace(Guid run, Action<DailyStopTrace>? publish = null, IQuiescenceClock? clock = null, Action<DailyStopSignal>? signal = null)
    {
        RunId = run;
        this.publish = publish;
        this.clock = clock ?? QuiescenceStopwatchClock.Instance;
        origin = this.clock.Timestamp;
        this.signal = signal;
    }
    internal void Record(DailyStopPhase phase, DailyStopResult result, int? code = null, Exception? error = null,
        QuiescencePhase? probe = null, QuiescenceTraceEvent? probeEvent = null, BrokerWorkerObservation? worker = null, QuiescenceErrorKind? classified = null, int? hResult = null, QuiescenceProcessFailure? processFailure = null)
    {
        try
        {
            if (!Enum.IsDefined(phase) ||
                !Enum.IsDefined(result) || probe is { } p && !Enum.IsDefined(p) || probeEvent is { } e && !Enum.IsDefined(e) ||
                classified is { } c && !Enum.IsDefined(c))
                return;
            processFailure ??= QuiescenceProcessProbe.Failure(error);
            if (processFailure is { } context && (!Enum.IsDefined(context.Api) || !Enum.IsDefined(context.Role)))
                processFailure = null;
            var kind = classified ?? (error switch
            {
                null => QuiescenceErrorKind.None,
                Win32Exception => QuiescenceErrorKind.Win32,
                UnauthorizedAccessException => QuiescenceErrorKind.Access,
                InvalidDataException => QuiescenceErrorKind.Data,
                IOException => QuiescenceErrorKind.Io,
                JsonException => QuiescenceErrorKind.Json,
                _ => QuiescenceErrorKind.Other
            });
            DailyStopSignal? compact = null;
            lock (sync)
            {
                var item = new DailyStopEntry(
                    ++sequence,
                    Math.Max(0, clock.Timestamp - origin),
                    phase,
                    result,
                    probe,
                    probeEvent,
                    kind,
                    hResult ?? error?.HResult ?? 0,
                    code ?? (error is Win32Exception win32 ? win32.NativeErrorCode : null),
                    worker?.RunId,
                    worker?.Daily?.InstanceId,
                    worker?.Daily?.PublicationId,
                    worker?.ObservedNativeRevision,
                    worker?.Daily?.SavedRevision,
                    worker?.Daily?.ListenerPort,
                    worker is null ? null : (worker.GateOpen ? 1 : 0) | (worker.NormalStopConfirmed ? 2 : 0) | (worker.SocketsClosed ? 4 : 0) | (worker.ControlPending ? 8 : 0),
                    processFailure?.Api,
                    processFailure?.Role,
                    processFailure?.ProcessId,
                    processFailure?.Wait,
                    processFailure?.WaitResult,
                    processFailure?.WaitError);
                bool first = firstFailure is null && (result is DailyStopResult.Fail or DailyStopResult.No);
                if (first)
                    firstFailure = item;
                int bit = phase switch
                {
                    DailyStopPhase.WorkerTerminal => 0,
                    DailyStopPhase.WorkerObserve when result == DailyStopResult.End => 1,
                    DailyStopPhase.WorkerProcessExit => 2,
                    DailyStopPhase.WorkerPumpExit => 3,
                    DailyStopPhase.WorkerConfirmedExit => 4,
                    DailyStopPhase.IntentDelete => 5,
                    DailyStopPhase.WorkerDispose => 6,
                    DailyStopPhase.DriverUnload => 7,
                    DailyStopPhase.ReleaseValidation => 8,
                    DailyStopPhase.StoppedPersist => 9,
                    DailyStopPhase.UnknownPersist => 10,
                    _ => -1
                };
                if (bit >= 0)
                {
                    seen |= 1 << bit;
                    if (result is DailyStopResult.End or DailyStopResult.Yes)
                        passed |= 1 << bit;
                }
                if (phase == DailyStopPhase.WorkerProcessExit && result == DailyStopResult.Observed && code is { } raw)
                {
                    rawExit = raw;
                    exitFlags |= 1;
                    if (raw == 0)
                        passed |= 1 << 2;
                }
                if (phase == DailyStopPhase.WorkerPumpExit && result == DailyStopResult.Observed && code is { } effective)
                {
                    pumpExit = effective;
                    exitFlags |= 2;
                    if (effective == 0)
                        passed |= 1 << 3;
                }
                int terminalBit = phase switch
                {
                    DailyStopPhase.StoppedPersist when result == DailyStopResult.End => 0,
                    DailyStopPhase.UnknownPersist when result == DailyStopResult.End => 1,
                    DailyStopPhase.StoppedPersist when result == DailyStopResult.Fail => 2,
                    DailyStopPhase.UnknownPersist when result == DailyStopResult.Fail => 3,
                    _ => -1
                };
                if (terminalBit >= 0 && (signalsEmitted & (1 << terminalBit)) == 0)
                {
                    signalsEmitted |= 1 << terminalBit;
                    compact = BuildSignal(item, result == DailyStopResult.End ? DailyStopSignalKind.PersistedState : DailyStopSignalKind.PersistenceFailure);
                }
                else if (first)
                    compact = BuildSignal(item, DailyStopSignalKind.FirstFailure);
                if (phase is DailyStopPhase.WorkerTerminal or DailyStopPhase.WorkerUnknown or DailyStopPhase.WorkerCompletion or DailyStopPhase.WorkerProcessExit or DailyStopPhase.WorkerStderr or DailyStopPhase.WorkerPumpExit or DailyStopPhase.WorkerPumpResult or DailyStopPhase.WorkerConfirmedExit or DailyStopPhase.IntentDelete or DailyStopPhase.WorkerDispose or DailyStopPhase.DriverUnload or DailyStopPhase.ReleaseValidation or DailyStopPhase.CompletionResult or DailyStopPhase.StoppedPersist or DailyStopPhase.UnknownPersist or DailyStopPhase.LatchedFailure)
                    milestones[phase] = item;
                if (probe is { } key &&
                    (key is QuiescencePhase.ExactSelfProcess or QuiescencePhase.MutexOpen or QuiescencePhase.MutexDispose or QuiescencePhase.DosMapping or QuiescencePhase.WfpOpen or QuiescencePhase.WfpProvider or QuiescencePhase.WfpSublayer or QuiescencePhase.WfpCallout0 or QuiescencePhase.WfpCallout1 or QuiescencePhase.WfpCallout2 or QuiescencePhase.WfpCallout3 or QuiescencePhase.WfpClose))
                {
                    if (result == DailyStopResult.Fail ||
                        probeEvent == QuiescenceTraceEvent.NativeResult || !probes.TryGetValue(key, out var previous) ||
                        previous.ProbeEvent != QuiescenceTraceEvent.NativeResult)
                        probes[key] = item;
                }
                if (entries.Count == Capacity)
                {
                    entries.Dequeue();
                    if (dropped < int.MaxValue)
                        dropped++;
                }
                entries.Enqueue(item);
            }
            // Separate fixed event path, before and independent of JSON snapshot/queue/sink.
            // Best effort only: never flush, wait for collector, retry, or change Stop outcome.
            if (compact is not null)
                try
                {
                    signal?.Invoke(compact);
                }
                catch { }
            // The production publisher only enqueues a bounded reference. Exceptions are advisory.
            try
            {
                publish?.Invoke(this);
            }
            catch { }
        }
        catch { /* No diagnostic failure changes the original action or exception. */ }
    }
    private DailyStopSignal BuildSignal(DailyStopEntry current, DailyStopSignalKind kind)
    {
        var first = firstFailure;
        int flags = exitFlags | (first?.Code is not null ? 4 : 0) | (first?.Probe is not null ? 8 : 0);
        return new(
            RunId, current.Sequence, (int)kind, (int)current.Phase, (int)current.Result,
            first is null ? -1 : (int)first.Phase, first is null ? -1 : (int)first.Result,
            first is null ? 0 : (int)first.Error, first?.HResult ?? 0, first?.Code ?? 0,
            first?.Probe is { } p ? (int)p : -1, seen, passed, rawExit, pumpExit, flags);
    }
    internal string Snapshot()
    {
        DailyStopEntry[] copy, kept, probeResults;
        DailyStopEntry? first;
        long last;
        int lost, lostSnapshots, errors;
        lock (sync)
        {
            copy = entries.ToArray();
            kept = milestones.Values.OrderBy(e => e.Sequence).ToArray();
            probeResults = probes.Values.OrderBy(e => e.Sequence).ToArray();
            first = firstFailure;
            last = sequence;
            lost = dropped;
            lostSnapshots = droppedSnapshots;
            errors = snapshotErrors;
        }
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        options.Converters.Add(new JsonStringEnumConverter());
        string json = JsonSerializer.Serialize(new
        {
            Schema = "Winflux.Daily.StopDiagnostic.v1",
            DiagnosticOnly = true,
            RunId,
            Frequency = clock.Frequency,
            ElapsedTicks = Math.Max(0, clock.Timestamp - origin),
            LastSequence = last,
            DroppedEvents = lost,
            DroppedSnapshots = lostSnapshots,
            SnapshotErrors = errors,
            FirstFailure = first,
            Milestones = kept,
            ProbeResults = probeResults,
            Events = copy
        }, options);
        if (Encoding.UTF8.GetByteCount(json) > MaximumSnapshotBytes)
            return JsonSerializer.Serialize(new
            {
                Schema = "Winflux.Daily.StopDiagnostic.v1",
                DiagnosticOnly = true,
                RunId,
                LastSequence = last,
                DroppedEvents = lost,
                DroppedSnapshots = lostSnapshots,
                SnapshotErrors = errors,
                FirstFailure = first,
                Milestones = kept,
                ProbeResults = probeResults,
                Truncated = true
            }, options);
        return json;
    }
    internal void SnapshotDropped()
    {
        lock (sync)
            if (droppedSnapshots < int.MaxValue)
                droppedSnapshots++;
    }
    internal void SnapshotFailed()
    {
        lock (sync)
            if (snapshotErrors < int.MaxValue)
                snapshotErrors++;
    }
    internal static T Call<T>(DailyStopTrace? trace, DailyStopPhase phase, Func<T> action)
    {
        trace?.Record(phase, DailyStopResult.Begin);
        try
        {
            T result = action();
            trace?.Record(phase, DailyStopResult.End);
            return result;
        }
        catch (Exception e)
        {
            trace?.Record(phase, DailyStopResult.Fail, error: e);
            throw;
        }
    }
    internal static void Call(DailyStopTrace? trace, DailyStopPhase phase, Action action) => Call(trace, phase, () =>
    {
        action();
        return true;
    });
    internal static async Task Await(DailyStopTrace? trace, DailyStopPhase phase, Func<Task> action)
    {
        trace?.Record(phase, DailyStopResult.Begin);
        try
        {
            await action();
            trace?.Record(phase, DailyStopResult.End);
        }
        catch (Exception e)
        {
            trace?.Record(phase, DailyStopResult.Fail, error: e);
            throw;
        }
    }
}

// Coalesced queue: a blocked/broken collector cannot block Stop or cause unbounded queued tasks.
internal sealed class DailyStopPublisher(Action<string> sink)
{
    internal const int Capacity = 8;
    private readonly object sync = new();
    private readonly Queue<DailyStopTrace> queue = new();
    private readonly HashSet<DailyStopTrace> pending = new();
    private bool draining;
    internal int Dropped
    {
        get; private set;
    }
    internal void Enqueue(DailyStopTrace trace)
    {
        lock (sync)
        {
            if (pending.Contains(trace))
                return;
            if (queue.Count == Capacity)
            {
                if (Dropped < int.MaxValue)
                    Dropped++;
                trace.SnapshotDropped();
                return;
            }
            pending.Add(trace);
            queue.Enqueue(trace);
            if (!draining)
            {
                draining = true;
                ThreadPool.QueueUserWorkItem(_ => Drain());
            }
        }
    }
    private void Drain()
    {
        while (true)
        {
            DailyStopTrace trace;
            lock (sync)
            {
                if (queue.Count == 0)
                {
                    draining = false;
                    return;
                }
                trace = queue.Dequeue();
                pending.Remove(trace);
            }
            try
            {
                sink(trace.Snapshot());
            }
            catch
            {
                trace.SnapshotFailed();
            }
        }
    }
}
[EventSource(Name = "Winflux-DailyStop-Diagnostics", Guid = "72E07483-E11E-4431-8CC0-B95DBBF439A1")]
internal sealed class DailyStopEventSource : EventSource
{
    public static class Keywords
    {
        public const EventKeywords StopDiagnostics = (EventKeywords)1;
    }
    private static readonly Lazy<DailyStopEventSource> source = new(() => new());
    private static readonly DailyStopPublisher publisher = new(json => source.Value.StopSnapshot(json));
    internal static void Enqueue(DailyStopTrace trace) => publisher.Enqueue(trace);
    internal static void EmitSignal(DailyStopSignal value)
    {
        try
        {
            source.Value.StopOutcome(
                value.RunId, value.Sequence, value.Kind, value.Phase, value.Result, value.FirstPhase,
                value.FirstResult, value.FirstError, value.HResult, value.NativeCode, value.FirstProbe, value.Seen,
                value.Passed, value.RawExit, value.PumpExit, value.Flags);
        }
        catch { }
    }
    [Event(1, Level = EventLevel.Informational, Keywords = Keywords.StopDiagnostics)]
    public void StopSnapshot(string snapshot)
    {
        if (IsEnabled())
            WriteEvent(1, snapshot);
    }
    [Event(2, Version = 1, Level = EventLevel.Informational, Keywords = Keywords.StopDiagnostics)]
    public void StopOutcome(
        Guid runId,
        long sequence,
        int kind,
        int phase,
        int result,
        int firstPhase,
        int firstResult,
        int firstError,
        int hResult,
        int nativeCode,
        int firstProbe,
        int seen,
        int passed,
        int rawExit,
        int pumpExit,
        int flags)
    {
        if (IsEnabled())
            WriteEvent(
                2, runId, sequence, kind, phase, result, firstPhase, firstResult, firstError, hResult, nativeCode,
                firstProbe, seen, passed, rawExit, pumpExit, flags);
    }
}
