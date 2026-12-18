using System.Diagnostics.Tracing;
using System.Collections.Concurrent;
using System.Reflection;
using AppRoute.Service;

internal static class DailyStopSignalChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        var signals=new List<DailyStopSignal>();Guid run=Guid.NewGuid();var trace=new DailyStopTrace(run,_=>throw new IOException("SECRET snapshot sink"),signal:signals.Add);
        trace.Record(DailyStopPhase.WorkerTerminal,DailyStopResult.Observed);
        trace.Record(DailyStopPhase.WorkerObserve,DailyStopResult.End);
        trace.Record(DailyStopPhase.WorkerProcessExit,DailyStopResult.Observed,0);
        trace.Record(DailyStopPhase.WorkerPumpExit,DailyStopResult.Observed,0);
        foreach(var phase in new[]{DailyStopPhase.WorkerConfirmedExit,DailyStopPhase.IntentDelete,DailyStopPhase.WorkerDispose,DailyStopPhase.DriverUnload,DailyStopPhase.ReleaseValidation})trace.Record(phase,phase==DailyStopPhase.WorkerConfirmedExit?DailyStopResult.Yes:DailyStopResult.End);
        trace.Record(DailyStopPhase.StoppedPersist,DailyStopResult.End);
        Check(signals.Count==1&&signals[0].RunId==run&&signals[0].Kind==(int)DailyStopSignalKind.PersistedState&&signals[0].Phase==(int)DailyStopPhase.StoppedPersist,"small successful final event is independent of broken snapshot delivery");
        var normal=signals[0];
        Check((normal.Seen&0x3FF)==0x3FF&&(normal.Passed&0x3FE)==0x3FE,"final event distinguishes received/validated terminal exit handles driver residual and persistence observations");
        Check((normal.Flags&3)==3&&normal.RawExit==0&&normal.PumpExit==0&&normal.FirstPhase==-1,"raw/effective zero exit have explicit presence and no invented first failure");
        for(int i=0;i<200;i++)trace.Record(DailyStopPhase.StoppedPersist,DailyStopResult.End);
        Check(signals.Count==1,"duplicate terminal writes do not amplify small events");

        signals.Clear();var failed=new DailyStopTrace(Guid.NewGuid(),signal:signals.Add);
        failed.Record(DailyStopPhase.WorkerProcessExit,DailyStopResult.Observed,0);
        failed.Record(DailyStopPhase.WorkerStderr,DailyStopResult.No,1);
        failed.Record(DailyStopPhase.WorkerPumpExit,DailyStopResult.Observed,1);
        failed.Record(DailyStopPhase.UnknownPersist,DailyStopResult.End);
        Check(signals.Count==2&&signals[0].Kind==(int)DailyStopSignalKind.FirstFailure&&signals[0].FirstPhase==(int)DailyStopPhase.WorkerStderr,"first failure emits once before terminal state");
        Check((signals[0].Flags&2)==0,"first-error signal does not invent an effective exit before it is observed");
        Check(signals[1].Sequence>signals[0].Sequence&&signals[1].RawExit==0&&signals[1].PumpExit==1&&signals[1].FirstPhase==signals[0].FirstPhase,"later Unknown retains original first failure and distinct effective exit");
        foreach(var phase in new[]{DailyStopPhase.WorkerDispose,DailyStopPhase.DriverUnload,DailyStopPhase.ReleaseValidation})
        {
            DailyStopSignal? item=null;var single=new DailyStopTrace(Guid.NewGuid(),signal:s=>item=s);
            single.Record(phase,DailyStopResult.Fail,error:new IOException("SECRET message/path/password"));
            Check(item is not null&&item.Kind==1&&item.FirstPhase==(int)phase&&item.FirstError==(int)QuiescenceErrorKind.Io,"fixed first-failure phase distinguishes disposal/unload/residual group");
        }
        signals.Clear();var persistence=new DailyStopTrace(Guid.NewGuid(),signal:signals.Add);
        persistence.Record(DailyStopPhase.StoppedPersist,DailyStopResult.Fail,error:new System.ComponentModel.Win32Exception(5,"SECRET"));
        Check(signals.Count==1&&signals[0].Kind==3&&signals[0].NativeCode==5&&(signals[0].Flags&4)!=0,"first persistence error uses one small failure event, never a persisted-success event");
        persistence.Record(DailyStopPhase.UnknownPersist,DailyStopResult.End);
        persistence.Record(DailyStopPhase.UnknownPersist,DailyStopResult.Fail);
        persistence.Record(DailyStopPhase.StoppedPersist,DailyStopResult.End);
        for(int i=0;i<100;i++){persistence.Record(DailyStopPhase.UnknownPersist,DailyStopResult.Fail);persistence.Record(DailyStopPhase.StoppedPersist,DailyStopResult.End);}
        Check(signals.Count==4,"all terminal outcome combinations stay bounded when first failure was itself persistence");
        signals.Clear();var max=new DailyStopTrace(Guid.NewGuid(),signal:signals.Add);
        max.Record(DailyStopPhase.DriverStop,DailyStopResult.Fail);
        foreach(var phase in new[]{DailyStopPhase.UnknownPersist,DailyStopPhase.StoppedPersist}){max.Record(phase,DailyStopResult.End);max.Record(phase,DailyStopResult.Fail);}
        Check(signals.Count==5,"at most five first/final small events exist per trace");
        signals.Clear();var probe=new DailyStopTrace(Guid.NewGuid(),signal:signals.Add);
        probe.Record(DailyStopPhase.ReleaseProbe,DailyStopResult.Fail,5,probe:QuiescencePhase.DosMapping,probeEvent:QuiescenceTraceEvent.Fail,classified:QuiescenceErrorKind.Win32,hResult:unchecked((int)0x80070005));
        Check(signals[0].FirstProbe==(int)QuiescencePhase.DosMapping&&(signals[0].Flags&12)==12&&signals[0].HResult==unchecked((int)0x80070005),"small first error preserves approved probe and numeric error presence");
        var throwing=new DailyStopTrace(Guid.NewGuid(),signal:_=>throw new IOException("SECRET collector"));
        Check(DailyStopTrace.Call(throwing,DailyStopPhase.StoppedPersist,()=>true),"small-event output exception cannot change original action result");
        var original=new IOException("SECRET original");Exception? caught=null;try{DailyStopTrace.Call(throwing,DailyStopPhase.UnknownPersist,()=>throw original);}catch(Exception e){caught=e;}
        Check(ReferenceEquals(original,caught),"small-event output exception cannot replace original failure");
        int attempts=0;var lost=new DailyStopTrace(Guid.NewGuid(),signal:_=>{attempts++;throw new IOException();});lost.Record(DailyStopPhase.StoppedPersist,DailyStopResult.End);lost.Record(DailyStopPhase.StoppedPersist,DailyStopResult.End);
        Check(attempts==1,"failed small-event delivery consumes its slot without diagnostic retry");
        signals.Clear();var other=new DailyStopTrace(Guid.NewGuid(),signal:signals.Add);other.Record(DailyStopPhase.UnknownPersist,DailyStopResult.End);
        Check(signals.Single().FirstPhase==-1&&signals.Single().RunId==other.RunId,"another run does not inherit first-failure identity");

        using(var release=new ManualResetEventSlim())
        {
            var blocked=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var publisher=new DailyStopPublisher(_=>{blocked.TrySetResult();release.Wait();});
            var compact=new ConcurrentQueue<DailyStopSignal>();var independent=new DailyStopTrace(Guid.NewGuid(),publisher.Enqueue,signal:compact.Enqueue);
            try
            {
                independent.Record(DailyStopPhase.Run,DailyStopResult.Observed);await blocked.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await Task.Run(()=>independent.Record(DailyStopPhase.StoppedPersist,DailyStopResult.End)).WaitAsync(TimeSpan.FromSeconds(3));
                Check(compact.TryPeek(out var small)&&small.Kind==2,"small event arrives while detailed queue consumer is blocked");
            }
            finally{release.Set();}
        }

        string manifest=EventSource.GenerateManifest(typeof(DailyStopEventSource),null,EventManifestOptions.Strict)??throw new Exception("Missing manifest");
        var xml=System.Xml.Linq.XDocument.Parse(manifest);var eventTwo=xml.Descendants().Single(e=>e.Name.LocalName=="event"&&(string?)e.Attribute("value")=="2");
        Check((string?)eventTwo.Attribute("version")=="1"&&((string?)eventTwo.Attribute("keywords"))!.Split(' ').Contains("StopDiagnostics"),"strict production manifest defines event 2 version 1 with declared keyword");
        var parameters=typeof(DailyStopEventSource).GetMethod("StopOutcome")!.GetParameters();
        Check(parameters.Length==16&&parameters.Count(p=>p.ParameterType==typeof(Guid))==1&&parameters.Count(p=>p.ParameterType==typeof(long))==1&&parameters.Count(p=>p.ParameterType==typeof(int))==14,"manifest method payload is fixed 80 bytes and contains no strings or arrays");
        using var listener=new Listener();using var source=new DailyStopEventSource();listener.EnableEvents(source,EventLevel.Informational,(EventKeywords)1);
        source.StopOutcome(normal.RunId,normal.Sequence,normal.Kind,normal.Phase,normal.Result,normal.FirstPhase,normal.FirstResult,normal.FirstError,normal.HResult,normal.NativeCode,normal.FirstProbe,normal.Seen,normal.Passed,normal.RawExit,normal.PumpExit,normal.Flags);
        var payload=await listener.Received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(payload.Length==16&&payload[0] is Guid identity&&identity==run&&payload[1] is long n&&n==normal.Sequence,"controlled in-process production EventSource emits typed event 2 payload");
        Check(listener.Errors==0,"controlled EventSource emits no ID0 construction/write error");
        Console.WriteLine($"ALL {passed} SMALL STOP SIGNAL CHECKS PASSED; controlled memory/managed EventListener only, no ETW session, SCM, device, VM or network.");
    }
    private sealed class Listener:EventListener
    {
        internal TaskCompletionSource<object?[]> Received=new(TaskCreationOptions.RunContinuationsAsynchronously);internal int Errors;
        protected override void OnEventWritten(EventWrittenEventArgs value)
        {
            if(value.EventSource.Name!="Winflux-DailyStop-Diagnostics")return;
            if(value.EventId==0)Interlocked.Increment(ref Errors);
            if(value.EventId==2)Received.TrySetResult(value.Payload!.ToArray());
        }
    }
}
