using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AppRoute.Service;

internal static class QuiescenceTraceChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception("FAILED: " + name); passed++; Console.WriteLine("PASS " + name); }
        Guid request = Guid.NewGuid(); string[] args = [ExperimentalQuiescence.Mode, request.ToString("D")];
        TimeSpan safety = TimeSpan.FromSeconds(5); // Test deadlock guard, never the tested observer clock.
        var clock = new ManualClock(); var expiry = NewSignal(); var original = new TaskCompletionSource<ExperimentalQuiescenceReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<ExperimentalQuiescenceReceipt>? queuedWork = null; int submissions = 0;
        var probe = new Probe(); using var output = new StringWriter(); using var errors = new CaptureWriter();
        var hooks = new QuiescenceRunTestHooks(clock, work => { submissions++; queuedWork = work; return original.Task; }, _ => expiry.Task, () => clock.Elapsed);
        Task<int> pending = ExperimentalQuiescence.RunAsync(args, probe, output, errors, testHooks: hooks);
        clock.Advance(TimeSpan.FromSeconds(21)); expiry.SetResult();
        await errors.First.Task.WaitAsync(safety);
        using (var snapshot = JsonDocument.Parse(errors.Lines.Single()))
        {
            Check(snapshot.RootElement.GetProperty("ActivePhase").GetString() == "Queued" && !snapshot.RootElement.GetProperty("WorkerStarted").GetBoolean(), "deterministic queued timeout identifies worker not yet begun");
        }
        Check(!pending.IsCompleted && probe.Calls == 0 && submissions == 1 && output.ToString() == "", "queued original task retained without replacement or receipt");
        original.SetResult(queuedWork!());
        Check(await pending.WaitAsync(safety) == 1 && errors.Lines.Count == 2 && submissions == 1 && output.ToString() == "", "late queued success remains failed after same original task returns");
        using (var returned = JsonDocument.Parse(errors.Lines.Last()))
            Check(returned.RootElement.GetProperty("Point").GetString() == "OriginalReturned" && returned.RootElement.GetProperty("QueueDelayTicks").GetInt64() == 21000, "queue delay survives bounded history and original-return snapshot");

        foreach (var phase in new[] { QuiescencePhase.Installation, QuiescencePhase.ScmBrokerOpen, QuiescencePhase.ExactSelfProcess,
            QuiescencePhase.MutexOpen, QuiescencePhase.DosMapping, QuiescencePhase.WfpOpen, QuiescencePhase.DbHeader,
            QuiescencePhase.FormatReadOnlyOpen, QuiescencePhase.FormatSelect, QuiescencePhase.FormatDispose,
            QuiescencePhase.OwnerSelect, QuiescencePhase.StateSelect, QuiescencePhase.StateDispose, QuiescencePhase.FinalRevalidation })
        {
            var c = new ManualClock(); var due = NewSignal(); var blocked = new Probe { BlockPhase = phase };
            using var stdout = new StringWriter(); using var stderr = new CaptureWriter(); int queued = 0;
            var h = new QuiescenceRunTestHooks(c, work => { queued++; return Task.Run(work); }, _ => due.Task, () => c.Elapsed, t => blocked.Trace = t);
            Task<int> call = ExperimentalQuiescence.RunAsync(args, blocked, stdout, stderr, testHooks: h);
            try
            {
                await blocked.Entered.Task.WaitAsync(safety);
                Check(stderr.Lines.IsEmpty && stdout.ToString() == "", phase + ": no per-phase output before timeout");
                c.Advance(TimeSpan.FromSeconds(21)); due.SetResult();
                await stderr.First.Task.WaitAsync(safety);
                using var snapshot = JsonDocument.Parse(stderr.Lines.Single());
                Check(snapshot.RootElement.GetProperty("ActivePhase").GetString() == phase.ToString() && snapshot.RootElement.GetProperty("WorkerStarted").GetBoolean(), phase + ": timeout identifies exact outstanding fixed phase");
                Check(!call.IsCompleted && !blocked.Resource.Disposed && queued == 1 && stdout.ToString() == "", phase + ": original work/resource held; no diagnostic writes before timeout");
            }
            finally { blocked.Release.Set(); }
            Check(await call.WaitAsync(safety) == 1 && blocked.Resource.DisposeCount == 1 && queued == 1 && stderr.Lines.Count == 2 && stdout.ToString() == "", phase + ": release once, no retry, no late receipt");
        }

        var fastClock = new ManualClock(); using var fastOut = new StringWriter(); using var fastError = new CaptureWriter(); var fastProbe = new Probe();
        var fastHooks = new QuiescenceRunTestHooks(fastClock, work => Task.FromResult(work()), _ => NewSignal().Task, () => fastClock.Elapsed);
        Check(await ExperimentalQuiescence.RunAsync(args, fastProbe, fastOut, fastError, testHooks: fastHooks) == 0 && fastError.Lines.IsEmpty, "early success has no diagnostic stderr");
        var receipt = ExperimentalQuiescence.ParseReceipt(Encoding.UTF8.GetBytes(fastOut.ToString()));
        Check(fastOut.ToString() == JsonSerializer.Serialize(receipt, ExperimentalQuiescence.Json) + Environment.NewLine && fastProbe.Calls == 3,
            "early stdout remains exactly one unchanged strict receipt serialization");

        var lateClock = new ManualClock(); using var lateOut = new StringWriter(); using var lateError = new CaptureWriter();
        var lateHooks = new QuiescenceRunTestHooks(lateClock, work => { var r = work(); lateClock.Advance(TimeSpan.FromSeconds(21)); return Task.FromResult(r); }, _ => NewSignal().Task, () => lateClock.Elapsed);
        Check(await ExperimentalQuiescence.RunAsync(args, new Probe(), lateOut, lateError, testHooks: lateHooks) == 1 && lateOut.ToString() == "" && lateError.Lines.Count == 2,
            "strict elapsed recheck refuses completion even when timer delivery is delayed");

        var tc = new ManualClock(); var trace = new QuiescenceTrace(request, tc); trace.Queued();
        for (int i = 0; i < 1000; i++) trace.Run(QuiescencePhase.OwnerSelect, () => true);
        const string secret = "secret-raw-path-config-message";
        try { trace.Run<int>(QuiescencePhase.StateSelect, () => throw new InvalidOperationException(new string('x', 100000) + secret)); } catch (InvalidOperationException) { }
        trace.NativeResult(QuiescencePhase.WfpProvider, 0x80320005);
        string json = trace.Run(QuiescencePhase.FinalRevalidation, () => trace.Snapshot(QuiescenceSnapshotPoint.Timeout));
        using (var doc = JsonDocument.Parse(json))
        {
            Check(Encoding.UTF8.GetByteCount(json) <= QuiescenceTrace.MaximumSnapshotBytes && doc.RootElement.GetProperty("Events").GetArrayLength() == QuiescenceTrace.Capacity && doc.RootElement.GetProperty("DroppedCount").GetInt32() > 0,
                "overflow keeps fixed-size recent history and explicit dropped count");
            Check(doc.RootElement.GetProperty("ActivePhase").GetString() == "FinalRevalidation" && !json.Contains(secret) && !json.Contains("InvalidOperationException") && json.Length < 8192,
                "active phase survives overflow; no raw path/config/message/arbitrary exception type");
            Check(doc.RootElement.GetProperty("Events").EnumerateArray().Any(e => e.GetProperty("Event").GetString() == "Fail" && e.GetProperty("Error").GetString() == "Other" && e.GetProperty("HResult").GetInt32() != 0),
                "bounded fixed error kind/HResult retained");
            Check(doc.RootElement.GetProperty("Events").EnumerateArray().Any(e => e.GetProperty("Event").GetString() == "NativeResult" && e.GetProperty("NativeCode").GetInt32() == unchecked((int)0x80320005)),
                "native return code retained without arbitrary values or messages");
        }

        var otherRequest = Guid.NewGuid(); var otherTrace = new QuiescenceTrace(otherRequest, tc); otherTrace.Queued();
        using (var otherSnapshot = JsonDocument.Parse(otherTrace.Snapshot(QuiescenceSnapshotPoint.Timeout)))
        using (var firstSnapshot = JsonDocument.Parse(trace.Snapshot(QuiescenceSnapshotPoint.Timeout)))
            Check(otherSnapshot.RootElement.GetProperty("RequestId").GetGuid() == otherRequest && otherSnapshot.RootElement.GetProperty("Events").GetArrayLength() == 1 &&
                !otherSnapshot.RootElement.GetProperty("WorkerStarted").GetBoolean() && firstSnapshot.RootElement.GetProperty("RequestId").GetGuid() == request && firstSnapshot.RootElement.GetProperty("Events").GetArrayLength() == QuiescenceTrace.Capacity,
                "requests keep independent queue/history without clearing or leaking another request");

        foreach (bool throwSink in new[] { true, false })
        {
            var c = new ManualClock(); var due = NewSignal(); var blocked = new Probe { BlockPhase = QuiescencePhase.WfpOpen };
            using var stdout = new StringWriter(); using var sink = new HostileWriter(throwSink); Task<ExperimentalQuiescenceReceipt>? worker = null;
            var h = new QuiescenceRunTestHooks(c, work => worker = Task.Run(work), _ => due.Task, () => c.Elapsed, t => blocked.Trace = t);
            Task<int> call = ExperimentalQuiescence.RunAsync(args, blocked, stdout, sink, testHooks: h);
            try
            {
                await blocked.Entered.Task.WaitAsync(safety); c.Advance(TimeSpan.FromSeconds(21)); due.SetResult(); await sink.Entered.Task.WaitAsync(safety);
                Check(!call.IsCompleted && !blocked.Resource.Disposed, "throwing/blocked diagnostic sink cannot bypass retaining original work");
                blocked.Release.Set(); await worker!.WaitAsync(safety);
                Check(blocked.Resource.Disposed && worker.IsCompleted, "sink IO does not hold recorder lock or prevent same original worker returning");
                if (!throwSink) Check(!call.IsCompleted, "blocked timeout sink delays parent continuation, not original worker or resource lifetime");
            }
            finally { blocked.Release.Set(); sink.Release.Set(); }
            Check(await call.WaitAsync(safety) == 1 && sink.Attempts == 2 && stdout.ToString() == "", "hostile sink cannot produce late success or extra snapshots");
        }
        Console.WriteLine($"ALL {passed} QUIESCENCE TRACE CHECKS PASSED; fixed fakes/clock/memory sinks only, no native probes.");
        return passed;
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class ManualClock : IQuiescenceClock
    {
        private long value;
        public long Timestamp => Interlocked.Read(ref value);
        public long Frequency => 1000;
        internal TimeSpan Elapsed => TimeSpan.FromMilliseconds(Timestamp);
        internal void Advance(TimeSpan time) => Interlocked.Add(ref value, (long)time.TotalMilliseconds);
    }
    private sealed class CaptureWriter : StringWriter
    {
        internal ConcurrentQueue<string> Lines { get; } = new();
        internal TaskCompletionSource First { get; } = NewSignal();
        public override void WriteLine(string? value) { if (value is not null) Lines.Enqueue(value); First.TrySetResult(); }
    }
    private sealed class HostileWriter(bool throws) : StringWriter
    {
        internal TaskCompletionSource Entered { get; } = NewSignal();
        internal ManualResetEventSlim Release { get; } = new();
        internal int Attempts;
        public override void WriteLine(string? value)
        {
            Interlocked.Increment(ref Attempts); Entered.TrySetResult();
            if (throws) throw new InvalidOperationException("private sink text");
            Release.Wait();
        }
    }
    private sealed class HeldResource
    {
        internal bool Disposed;
        internal int DisposeCount;
    }
    private sealed class Probe : IQuiescenceProbe
    {
        internal QuiescenceTrace? Trace;
        internal QuiescencePhase? BlockPhase;
        internal TaskCompletionSource Entered { get; } = NewSignal();
        internal ManualResetEventSlim Release { get; } = new();
        internal HeldResource Resource { get; } = new();
        internal int Calls;
        private void Block()
        {
            var phase = BlockPhase!.Value;
            if (phase is QuiescencePhase.FormatDispose or QuiescencePhase.StateDispose)
            {
                using var owned = QuiescenceTrace.Own(Trace, QuiescencePhase.StateConnectionCreate, phase, () => new FakeDisposable(() => { Entered.SetResult(); Release.Wait(); Resource.Disposed = true; Resource.DisposeCount++; }));
            }
            else
                QuiescenceTrace.Call(Trace, phase, () =>
                {
                    using var owned = QuiescenceTrace.Own(Trace, QuiescencePhase.StateConnectionCreate, QuiescencePhase.StateDispose, () => new FakeDisposable(() => { Resource.Disposed = true; Resource.DisposeCount++; }));
                    Entered.SetResult(); Release.Wait();
                });
        }
        public QuiescenceInstallation VerifyInstallationReadOnly()
        {
            Calls++; if (BlockPhase == QuiescencePhase.Installation) Block(); string root = BrokerInstallation.ExpectedRoot;
            return new("S-1-5-21-101-202-303-1001", root, Path.Combine(root,"AppRoute.Service.exe"), Path.Combine(root,"driver","AppRoute.sys"), @"Global\AppRoute.Experimental.Worker.S-1-5-21-101-202-303-1001",new string('A',64),new string('B',64));
        }
        public QuiescenceNativeEvidence ObserveNative(QuiescenceInstallation installation)
        {
            Calls++; if (BlockPhase is QuiescencePhase.ScmBrokerOpen or QuiescencePhase.ExactSelfProcess or QuiescencePhase.MutexOpen or QuiescencePhase.DosMapping or QuiescencePhase.WfpOpen) Block();
            return new(1,1,true,true,false,false,true,2,0x80320005,0x80320007,[0x80320001,0x80320001,0x80320001,0x80320001]);
        }
        public QuiescenceRuntimeEvidence ObserveRuntimeReadOnly(QuiescenceInstallation installation)
        {
            Calls++; if (BlockPhase is not null && BlockPhase is not (QuiescencePhase.Installation or QuiescencePhase.ScmBrokerOpen or QuiescencePhase.ExactSelfProcess or QuiescencePhase.MutexOpen or QuiescencePhase.DosMapping or QuiescencePhase.WfpOpen)) Block();
            return new("Idle",[new("runtime/experiment.db",new string('C',64),4096)],["runtime"]);
        }
    }
    private sealed class FakeDisposable(Action dispose) : IDisposable { public void Dispose() => dispose(); }
}
