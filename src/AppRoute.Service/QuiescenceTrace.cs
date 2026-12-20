using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AppRoute.Service;

// Fixed labels only. No paths, values, exception messages or arbitrary event strings.
internal enum QuiescencePhase
{
    None, Queued, Worker, Installation, SystemIdentity, Native, NativeValidation,
    ScmBrokerOpen, ScmDriverOpen, ScmBrokerConfig, ScmDriverConfig, ScmBrokerStatus, ScmDriverStatus,
    ScmDriverDispose, ScmBrokerDispose, ExactSelfProcess, MutexOpen, MutexDispose, DosMapping,
    WfpOpen, WfpProvider, WfpSublayer, WfpCallout0, WfpCallout1, WfpCallout2, WfpCallout3, WfpFree, WfpClose,
    Runtime, RuntimeInventory, RuntimeFileAcl, DbGuardOpen, DbHeader, DbGuardDispose,
    RuntimeFormat, FormatGuardOpen, FormatHeader, FormatGuardDispose, FormatConnectionCreate,
    FormatReadOnlyOpen, FormatSelect, FormatDispose, StateConnectionCreate, StateReadOnlyOpen,
    OwnerSelect, StateSelect, StateParse, StateDispose, DbHash, FinalRevalidation,
    RuntimeValidation, ReceiptSerialization, ReceiptOutput
}
internal enum QuiescenceTraceEvent
{
    Begin, End, Fail, NativeResult
}
internal enum QuiescenceErrorKind
{
    None, Win32, Sqlite, Access, Data, Io, Json, Other
}
internal enum QuiescenceSnapshotPoint
{
    Timeout, OriginalReturned
}
internal interface IQuiescenceClock
{
    long Timestamp
    {
        get;
    }
    long Frequency
    {
        get;
    }
}
internal sealed class QuiescenceStopwatchClock : IQuiescenceClock
{
    internal static readonly QuiescenceStopwatchClock Instance = new();
    public long Timestamp => Stopwatch.GetTimestamp();
    public long Frequency => Stopwatch.Frequency;
}

// Test-only scheduler/clock seams. Production always uses the existing Task.Run/Task.Delay.
internal sealed record QuiescenceRunTestHooks(IQuiescenceClock Clock,
    Func<Func<ExperimentalQuiescenceReceipt>, Task<ExperimentalQuiescenceReceipt>> Queue,
    Func<TimeSpan, Task> Delay, Func<TimeSpan> Elapsed, Action<QuiescenceTrace>? TraceCreated = null);

internal sealed class QuiescenceTrace
{
    internal const int Capacity = 32, MaximumSnapshotBytes = 8192;
    private readonly object sync = new();
    private readonly IQuiescenceClock clock;
    private readonly DailyStopTrace? stopDiagnostic;
    private readonly Guid request;
    private readonly long origin;
    private readonly Entry[] history = new Entry[Capacity];
    private int count, cursor, dropped;
    private long next, activeId, activeStart, queuedAt, workerAt;
    private QuiescencePhase active;
    private bool workerStarted;
    internal QuiescenceTrace(Guid request, IQuiescenceClock? clock = null, DailyStopTrace? stopDiagnostic = null)
    {
        this.request = request;
        this.clock = clock ?? QuiescenceStopwatchClock.Instance;
        origin = this.clock.Timestamp;
        this.stopDiagnostic = stopDiagnostic;
    }
    private readonly record struct Entry(long Id, long Parent, QuiescencePhase Phase, QuiescenceTraceEvent Event,
        long Ticks, QuiescenceErrorKind Error, int HResult, int? NativeCode);
    private readonly record struct Frame(long Id, long Parent, QuiescencePhase ParentPhase, long ParentStart, QuiescencePhase Phase);
    private long Now => Math.Max(0, clock.Timestamp - origin);
    private void Add(Entry entry, QuiescenceProcessFailure? processFailure = null)
    {
        if (count == Capacity)
        {
            if (dropped < int.MaxValue)
                dropped++;
        }
        else
            count++;
        history[cursor] = entry;
        cursor = (cursor + 1) % Capacity;
        stopDiagnostic?.Record(DailyStopPhase.ReleaseProbe, entry.Event switch
        {
            QuiescenceTraceEvent.Begin => DailyStopResult.Begin,
            QuiescenceTraceEvent.End => DailyStopResult.End,
            QuiescenceTraceEvent.Fail => DailyStopResult.Fail,
            _ => DailyStopResult.Observed
        }, entry.NativeCode, probe: entry.Phase, probeEvent: entry.Event, classified: entry.Error, hResult: entry.HResult, processFailure: processFailure);
    }
    internal void ProcessWait(QuiescenceProcessFailure evidence)
    {
        lock (sync)
            Add(new(++next, activeId, QuiescencePhase.ExactSelfProcess, QuiescenceTraceEvent.NativeResult,
            Now, QuiescenceErrorKind.None, 0, null), evidence);
    }
    internal void Queued()
    {
        lock (sync)
        {
            queuedAt = Now;
            active = QuiescencePhase.Queued;
            activeId = ++next;
            activeStart = queuedAt;
            Add(new(activeId, 0, active, QuiescenceTraceEvent.Begin, queuedAt, QuiescenceErrorKind.None, 0, null));
        }
    }
    private Frame Begin(QuiescencePhase phase)
    {
        if (!Enum.IsDefined(phase))
            phase = QuiescencePhase.None;
        lock (sync)
        {
            long now = Now;
            if (phase == QuiescencePhase.Worker && !workerStarted)
            {
                workerStarted = true;
                workerAt = now;
                Add(new(activeId, 0, QuiescencePhase.Queued, QuiescenceTraceEvent.End, now, QuiescenceErrorKind.None, 0, null));
                activeId = 0;
                active = QuiescencePhase.None;
                activeStart = 0;
            }
            var frame = new Frame(++next, activeId, active, activeStart, phase);
            activeId = frame.Id;
            active = phase;
            activeStart = now;
            Add(new(frame.Id, frame.Parent, phase, QuiescenceTraceEvent.Begin, now, QuiescenceErrorKind.None, 0, null));
            return frame;
        }
    }
    private void End(Frame frame, Exception? error)
    {
        lock (sync)
        {
            var kind = error switch
            {
                null => QuiescenceErrorKind.None,
                Win32Exception => QuiescenceErrorKind.Win32,
                SqliteException => QuiescenceErrorKind.Sqlite,
                UnauthorizedAccessException => QuiescenceErrorKind.Access,
                InvalidDataException => QuiescenceErrorKind.Data,
                IOException => QuiescenceErrorKind.Io,
                JsonException => QuiescenceErrorKind.Json,
                _ => QuiescenceErrorKind.Other
            };
            int? native = error is Win32Exception w ? w.NativeErrorCode : error is SqliteException s ? s.SqliteErrorCode : null;
            Add(new(frame.Id, frame.Parent, frame.Phase, error is null ? QuiescenceTraceEvent.End : QuiescenceTraceEvent.Fail,
                Now, kind, error?.HResult ?? 0, native), QuiescenceProcessProbe.Failure(error));
            activeId = frame.Parent;
            active = frame.ParentPhase;
            activeStart = frame.ParentStart;
        }
    }
    internal T Run<T>(QuiescencePhase phase, Func<T> action)
    {
        var frame = Begin(phase);
        try
        {
            T value = action();
            End(frame, null);
            return value;
        }
        catch (Exception e)
        {
            End(frame, e);
            throw;
        }
    }
    internal void NativeResult(QuiescencePhase phase, uint code)
    {
        if (!Enum.IsDefined(phase))
            phase = QuiescencePhase.None;
        lock (sync)
            Add(new(activeId, 0, phase, QuiescenceTraceEvent.NativeResult, Now, QuiescenceErrorKind.None, 0, unchecked((int)code)));
    }
    internal static T Call<T>(QuiescenceTrace? trace, QuiescencePhase phase, Func<T> action) => trace is null ? action() : trace.Run(phase, action);
    internal static void Call(QuiescenceTrace? trace, QuiescencePhase phase, Action action) => Call(trace, phase, () =>
    {
        action();
        return true;
    });
    internal sealed class Resource<T>(QuiescenceTrace? trace, QuiescencePhase dispose, T value) : IDisposable where T : IDisposable
    {
        internal T Value { get; } = value;
        public void Dispose() => Call(trace, dispose, Value.Dispose);
    }
    internal static Resource<T> Own<T>(QuiescenceTrace? trace, QuiescencePhase create, QuiescencePhase dispose, Func<T> acquire) where T : IDisposable =>
        new(trace, dispose, Call(trace, create, acquire));

    internal string Snapshot(QuiescenceSnapshotPoint point)
    {
        if (!Enum.IsDefined(point))
            point = QuiescenceSnapshotPoint.Timeout;
        // Copy under a short memory-only lock; serialization/sink never holds the worker lock.
        Entry[] copy;
        long now, currentId, currentStart, queue, worker;
        QuiescencePhase current;
        int lost;
        bool started;
        lock (sync)
        {
            copy = new Entry[count];
            for (int i = 0; i < count; i++)
                copy[i] = history[(cursor - count + i + Capacity) % Capacity];
            now = Now;
            current = active;
            currentId = activeId;
            currentStart = activeStart;
            lost = dropped;
            started = workerStarted;
            queue = queuedAt;
            worker = workerAt;
        }
        string json = JsonSerializer.Serialize(new
        {
            Schema = "AppRoute.QuiescenceTrace.v1",
            DiagnosticOnly = true,
            RequestId = request,
            Point = point.ToString(),
            Notice = point == QuiescenceSnapshotPoint.Timeout ? "Winflux quiescence observation timed out: no successful receipt." : "Winflux same original observation returned after timeout: no successful receipt.",
            Frequency = clock.Frequency,
            ElapsedTicks = now,
            WorkerStarted = started,
            QueuedTicks = queue,
            WorkerBeginTicks = started ? (long?)worker : null,
            QueueDelayTicks = started ? worker - queue : (long?)null,
            ActivePhase = current.ToString(),
            ActiveId = currentId,
            ActiveBeginTicks = currentStart,
            DroppedCount = lost,
            Events = copy.Select(e => new
            {
                e.Id,
                e.Parent,
                Phase = e.Phase.ToString(),
                Event = e.Event.ToString(),
                e.Ticks,
                Error = e.Error.ToString(),
                e.HResult,
                e.NativeCode
            })
        });
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaximumSnapshotBytes)
            return JsonSerializer.Serialize(new
            {
                Schema = "AppRoute.QuiescenceTrace.v1",
                DiagnosticOnly = true,
                RequestId = request,
                Point = point.ToString(),
                ActivePhase = current.ToString(),
                WorkerStarted = started,
                DroppedCount = lost,
                Truncated = true
            });
        return json;
    }
    internal void WriteSnapshot(TextWriter sink, QuiescenceSnapshotPoint point)
    {
        try
        {
            sink.WriteLine(Snapshot(point));
        }
        catch (Exception) { /* A diagnostic sink cannot bypass retaining/observing the original task. */ }
    }
}
