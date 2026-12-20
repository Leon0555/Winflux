using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Security.Principal;
using System.Reflection;
using System.Diagnostics.Tracing;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyStopDiagnosticChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        JsonElement Snapshot(DailyStopTrace trace)=>JsonDocument.Parse(trace.Snapshot()).RootElement.Clone();
        bool Has(DailyStopTrace trace,string phase,string result)=>Snapshot(trace).GetProperty("Events").EnumerateArray().Concat(Snapshot(trace).GetProperty("Milestones").EnumerateArray()).Any(e=>e.GetProperty("Phase").GetString()==phase&&e.GetProperty("Result").GetString()==result);
        foreach(var api in Enum.GetValues<QuiescenceProcessApi>())
        foreach(var role in new[]{QuiescenceProcessRole.Self,QuiescenceProcessRole.SameBasenameCandidate})
        {
            uint pid=role==QuiescenceProcessRole.Self?42u:43u;int calls=0;
            var nativeOriginal=new Win32Exception(5,"SECRET path/username/message");var signals=new List<DailyStopSignal>();var detail=new DailyStopTrace(Guid.NewGuid(),signal:signals.Add);var q=new QuiescenceTrace(Guid.NewGuid(),stopDiagnostic:detail);
            Exception? nativeCaught=null;try{QuiescenceTrace.Call(q,QuiescencePhase.ExactSelfProcess,()=>QuiescenceProcessProbe.Call<int>(api,role,pid,()=>{calls++;throw nativeOriginal;}));}catch(Exception error){nativeCaught=error;}
            Check(ReferenceEquals(nativeCaught,nativeOriginal)&&nativeOriginal.NativeErrorCode==5&&nativeCaught.HResult==nativeOriginal.HResult&&calls==1,"process-call annotation preserves original Win32 exception/error and never retries");
            detail.Record(DailyStopPhase.UnknownPersist,DailyStopResult.End);for(int i=0;i<100;i++)detail.Record(DailyStopPhase.Run,DailyStopResult.Observed);
            var first=Snapshot(detail).GetProperty("FirstFailure");
            Check(first.GetProperty("ProcessApi").GetString()==api.ToString()&&first.GetProperty("ProcessRole").GetString()==role.ToString()&&first.GetProperty("ProcessId").GetUInt32()==pid&&first.GetProperty("Code").GetInt32()==5&&first.GetProperty("Probe").GetString()=="ExactSelfProcess","original process API/self-or-candidate/PID survive bounded Stop first-failure retention");
            Check(!detail.Snapshot().Contains("SECRET",StringComparison.Ordinal)&&Encoding.UTF8.GetByteCount(detail.Snapshot())<=DailyStopTrace.MaximumSnapshotBytes&&signals.Count==2&&signals[0].NativeCode==5&&signals[0].FirstProbe==(int)QuiescencePhase.ExactSelfProcess,"process context leaks no exception text and leaves compact signal/error semantics unchanged");
        }
        Check(QuiescenceProcessProbe.Call(QuiescenceProcessApi.Process32Next,QuiescenceProcessRole.Snapshot,0,()=>false)==false&&QuiescenceProcessProbe.Failure(new Win32Exception(5)) is null,"normal enumeration end and unannotated errors acquire no invented process context");
        int imageCalls=0,waitCalls=0;
        string? QueryExit(QuiescenceProcessRole role,QuiescenceProcessApi api,int code,Func<uint> wait)
            =>QuiescenceProcessProbe.InitialImage(role,()=>QuiescenceProcessProbe.Call<string>(api,role,600,()=>{imageCalls++;throw new Win32Exception(code,"SECRET exit race");}),()=>{waitCalls++;return wait();});
        foreach(int code in new[]{5,31})
        {int priorImage=imageCalls,priorWait=waitCalls;Check(QueryExit(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.QueryFullProcessImageName,code,()=>0) is null&&imageCalls==priorImage+1&&waitCalls==priorWait+1,"only exact initial candidate image error5/31 plus retained WAIT_OBJECT_0 excludes exited candidate without retry");}
        foreach(int code in new[]{5,31})
        foreach(uint wait in new[]{258u,uint.MaxValue,128u,1u})
        {
            var source=new Win32Exception(code,"SECRET original image failure");Exception? observed=null;var stop=new DailyStopTrace(Guid.NewGuid());var q=new QuiescenceTrace(Guid.NewGuid(),stopDiagnostic:stop);
            try{QuiescenceTrace.Call(q,QuiescencePhase.ExactSelfProcess,()=>QuiescenceProcessProbe.InitialImage(QuiescenceProcessRole.SameBasenameCandidate,()=>QuiescenceProcessProbe.Call<string>(QuiescenceProcessApi.QueryFullProcessImageName,QuiescenceProcessRole.SameBasenameCandidate,600,()=>throw source),()=>wait));}catch(Exception error){observed=error;}
            var first=Snapshot(stop).GetProperty("FirstFailure");Check(ReferenceEquals(source,observed)&&first.GetProperty("Code").GetInt32()==code&&first.GetProperty("ProcessApi").GetString()=="QueryFullProcessImageName"&&first.GetProperty("ProcessId").GetUInt32()==600,"live/failed/unknown retained wait preserves original image error and first-failure context");
        }
        foreach(var pair in new[]{(QuiescenceProcessRole.Self,QuiescenceProcessApi.QueryFullProcessImageName,31),(QuiescenceProcessRole.Self,QuiescenceProcessApi.QueryFullProcessImageName,5),(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.QueryFullProcessImageName,87),(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.QueryFullProcessImageNameRecheck,31),(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.QueryFullProcessImageNameRecheck,5),(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.OpenProcess,31),(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.OpenProcess,5)})
        {int prior=waitCalls;bool refused=false;try{QueryExit(pair.Item1,pair.Item2,pair.Item3,()=>0);}catch(Win32Exception){refused=true;}Check(refused&&waitCalls==prior,"self, other errors, recheck and failed handle acquisition never use exit exclusion");}
        foreach(int code in new[]{5,31})
        {
        var waitError=new Win32Exception(code);Exception? retainedError=null;
        try{QuiescenceProcessProbe.InitialImage(QuiescenceProcessRole.SameBasenameCandidate,()=>QuiescenceProcessProbe.Call<string>(QuiescenceProcessApi.QueryFullProcessImageName,QuiescenceProcessRole.SameBasenameCandidate,600,()=>throw waitError),()=>throw new IOException("SECRET wait failure"));}catch(Exception error){retainedError=error;}
        Check(ReferenceEquals(waitError,retainedError),"throwing retained wait cannot replace the first image-query failure");
        int advanced=0,present=0;foreach(bool exited in new[]{true,false})
        {string? image=exited?QueryExit(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.QueryFullProcessImageName,code,()=>0):QuiescenceProcessProbe.InitialImage(QuiescenceProcessRole.Self,()=>"fixed-self",()=>throw new Exception());if(image is not null)present++;advanced++;}
        Check(advanced==2&&present==1,"excluded candidate falls through to next snapshot entry and leaves self-present validation mandatory");
        }
        int unannotatedWaits=0;bool unannotatedRefused=false;
        try{QuiescenceProcessProbe.InitialImage(QuiescenceProcessRole.SameBasenameCandidate,()=>throw new Win32Exception(5),()=>{unannotatedWaits++;return 0;});}catch(Win32Exception){unannotatedRefused=true;}
        Check(unannotatedRefused&&unannotatedWaits==0,"unannotated access denial cannot acquire an invented initial-query identity");
        foreach(int code in new[]{5,31})
        foreach(uint outcome in new[]{0u,258u,uint.MaxValue,128u})
        {
            uint budget=QuiescenceProcessProbe.ExitWaitBudgetMilliseconds;int calls=0;uint duration=uint.MaxValue;var source=new Win32Exception(code);Exception? observed=null;string? image="unresolved";
            try{image=QuiescenceProcessProbe.InitialImage(QuiescenceProcessRole.SameBasenameCandidate,()=>QuiescenceProcessProbe.Call<string>(QuiescenceProcessApi.QueryFullProcessImageName,QuiescenceProcessRole.SameBasenameCandidate,600,()=>throw source),()=>QuiescenceProcessProbe.WaitForExitOnce(ms=>{calls++;duration=ms;return outcome;},ref budget));}catch(Exception error){observed=error;}
            Check(calls==1&&duration==250&&budget==0&&(outcome==0?image is null&&observed is null:ReferenceEquals(source,observed)),"eligible initial error5/31 gets exactly one 250ms retained-handle wait; only signaled is excluded");
            Check(QuiescenceProcessProbe.Failure(source)!.WaitResult==outcome&&source.NativeErrorCode==code,"bounded grace keeps exact D51 wait result and original query error");
            uint later=uint.MaxValue;QuiescenceProcessProbe.WaitForExitOnce(ms=>{later=ms;return 0;},ref budget);Check(later==0,"another candidate in same probe cannot receive a second grace budget");
        }
        foreach(bool native in new[]{false,true})
        {
            uint budget=250;var source=new Win32Exception(5);Exception? observed=null;
            try{QuiescenceProcessProbe.InitialImage(QuiescenceProcessRole.SameBasenameCandidate,()=>QuiescenceProcessProbe.Call<string>(QuiescenceProcessApi.QueryFullProcessImageName,QuiescenceProcessRole.SameBasenameCandidate,600,()=>throw source),()=>QuiescenceProcessProbe.WaitForExitOnce(_=>throw(native?new Win32Exception(6):new IOException()),ref budget));}catch(Exception error){observed=error;}
            Check(ReferenceEquals(source,observed)&&budget==0&&QuiescenceProcessProbe.Failure(source)!.Wait==(native?QuiescenceProcessWait.Failed:QuiescenceProcessWait.Exception),"failed/throwing bounded wait spends budget but preserves original first failure and Unknown semantics");
        }
        foreach(var refused in new[]{(QuiescenceProcessRole.Self,QuiescenceProcessApi.QueryFullProcessImageName,5),(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.OpenProcess,5),(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.QueryFullProcessImageNameRecheck,31),(QuiescenceProcessRole.SameBasenameCandidate,QuiescenceProcessApi.QueryFullProcessImageName,87)})
        {
            uint budget=250;bool failed=false;try{QuiescenceProcessProbe.InitialImage(refused.Item1,()=>QuiescenceProcessProbe.Call<string>(refused.Item2,refused.Item1,600,()=>throw new Win32Exception(refused.Item3)),()=>QuiescenceProcessProbe.WaitForExitOnce(_=>throw new Exception("must not wait"),ref budget));}catch(Win32Exception){failed=true;}
            Check(failed&&budget==250,"self, missing handle, recheck and general errors never consume the exit grace");
        }
        foreach(var sample in new[]{(0u,QuiescenceProcessWait.Signaled),(258u,QuiescenceProcessWait.Timeout),(uint.MaxValue,QuiescenceProcessWait.Failed),(128u,QuiescenceProcessWait.Unexpected)})
        {
            var imageFailure=new Win32Exception(5,"SECRET image");var diagnostic=new DailyStopTrace(Guid.NewGuid());var q=new QuiescenceTrace(Guid.NewGuid(),stopDiagnostic:diagnostic);int waits=0;Exception? observed=null;
            try{QuiescenceTrace.Call(q,QuiescencePhase.ExactSelfProcess,()=>QuiescenceProcessProbe.InitialImage(QuiescenceProcessRole.SameBasenameCandidate,()=>QuiescenceProcessProbe.Call<string>(QuiescenceProcessApi.QueryFullProcessImageName,QuiescenceProcessRole.SameBasenameCandidate,600,()=>throw imageFailure),()=>{waits++;return sample.Item1;},q.ProcessWait));}catch(Exception error){observed=error;}
            var evidence=QuiescenceProcessProbe.Failure(imageFailure)!;
            Check(waits==1&&evidence.Wait==sample.Item2&&evidence.WaitResult==sample.Item1&&evidence.WaitError is null&&(sample.Item1==0?observed is null:ReferenceEquals(imageFailure,observed)),"one retained wait records exact fixed result without changing exclusion or imageFailure failure");
            var snapshot=Snapshot(diagnostic);var row=sample.Item1==0?snapshot.GetProperty("ProbeResults")[0]:snapshot.GetProperty("FirstFailure");
            Check(row.GetProperty("ProcessWait").GetString()==sample.Item2.ToString()&&row.GetProperty("ProcessWaitResult").GetUInt32()==sample.Item1&&!diagnostic.Snapshot().Contains("SECRET"),"same-run bounded Stop snapshot preserves retained wait outcome including excluded signaled candidate");
        }
        foreach(bool native in new[]{false,true})
        {
            var imageFailure=new Win32Exception(5);Exception? observed=null;
            try{QuiescenceProcessProbe.InitialImage(QuiescenceProcessRole.SameBasenameCandidate,()=>QuiescenceProcessProbe.Call<string>(QuiescenceProcessApi.QueryFullProcessImageName,QuiescenceProcessRole.SameBasenameCandidate,600,()=>throw imageFailure),()=>throw(native?new Win32Exception(6,"SECRET wait"):new IOException("SECRET wait")),_=>throw new IOException("SECRET sink"));}catch(Exception error){observed=error;}
            var evidence=QuiescenceProcessProbe.Failure(imageFailure)!;
            Check(ReferenceEquals(imageFailure,observed)&&evidence.Wait==(native?QuiescenceProcessWait.Failed:QuiescenceProcessWait.Exception)&&evidence.WaitError==(native?6:null)&&evidence.WaitResult==(native?uint.MaxValue:null),"wait native error/exception and hostile diagnostic sink preserve imageFailure image failure");
        }
        var trace=new DailyStopTrace(Guid.NewGuid());var secret=new MessageBomb();
        trace.Record(DailyStopPhase.StopSend,DailyStopResult.Fail,error:secret);
        for(int i=0;i<200;i++)trace.Record(DailyStopPhase.DriverWait,DailyStopResult.Observed,3);
        var overflow=Snapshot(trace);
        Check(overflow.GetProperty("Events").GetArrayLength()==DailyStopTrace.Capacity&&overflow.GetProperty("DroppedEvents").GetInt32()>0,"bounded ring reports overflow");
        Check(overflow.GetProperty("FirstFailure").GetProperty("Phase").GetString()=="StopSend","first failure survives ring overflow");
        Check(!trace.Snapshot().Contains("SECRET",StringComparison.Ordinal)&&Encoding.UTF8.GetByteCount(trace.Snapshot())<=DailyStopTrace.MaximumSnapshotBytes,"diagnostic ignores arbitrary exception messages/data and remains bounded");
        long sequence=overflow.GetProperty("LastSequence").GetInt64();trace.Record((DailyStopPhase)999,DailyStopResult.Fail);Check(Snapshot(trace).GetProperty("LastSequence").GetInt64()==sequence,"arbitrary phase values cannot become event strings");
        var throwing=new DailyStopTrace(Guid.NewGuid(),_=>throw new IOException("SECRET sink"));
        Check(DailyStopTrace.Call(throwing,DailyStopPhase.DriverStop,()=>42)==42,"diagnostic enqueue failure cannot change action result");
        Exception original=new IOException("SECRET original");Exception? caught=null;try{DailyStopTrace.Call(throwing,DailyStopPhase.DriverStop,()=>throw original);}catch(Exception e){caught=e;}
        Check(ReferenceEquals(caught,original),"diagnostic wrapper preserves exact original exception");
        var brokenPublisher=new DailyStopPublisher(_=>throw new IOException("SECRET collector"));var broken=new DailyStopTrace(Guid.NewGuid(),brokenPublisher.Enqueue);broken.Record(DailyStopPhase.Run,DailyStopResult.Observed);
        await Wait(()=>Snapshot(broken).GetProperty("SnapshotErrors").GetInt32()>0);Check(DailyStopTrace.Call(broken,DailyStopPhase.DriverStop,()=>true),"collector serialization/output failure remains advisory and counted");
        var maximal=new DailyStopTrace(Guid.NewGuid());
        var identityFields=new BrokerWorkerObservation("terminal",Guid.NewGuid(),long.MaxValue,false,true,true,false,null,new(Guid.NewGuid(),Guid.NewGuid(),long.MaxValue,65535));
        foreach(var phase in Enum.GetValues<DailyStopPhase>())maximal.Record(phase,DailyStopResult.Fail,int.MinValue,new Win32Exception(5,"SECRET"),worker:identityFields);
        foreach(var probe in Enum.GetValues<QuiescencePhase>())maximal.Record(DailyStopPhase.ReleaseProbe,DailyStopResult.Observed,int.MinValue,probe:probe,probeEvent:QuiescenceTraceEvent.NativeResult,worker:identityFields);
        Check(Encoding.UTF8.GetByteCount(maximal.Snapshot())<=DailyStopTrace.MaximumSnapshotBytes&&Snapshot(maximal).GetProperty("FirstFailure").GetProperty("Sequence").GetInt64()==1,"maximum identity/probe payload preserves first failure within snapshot bound");
        var provider=typeof(DailyStopEventSource).GetCustomAttribute<EventSourceAttribute>()!;
        Check(provider.Guid=="72E07483-E11E-4431-8CC0-B95DBBF439A1"&&typeof(DailyStopEventSource).GetMethod("StopSnapshot")!.GetCustomAttribute<EventAttribute>()!.EventId==1,"offline metadata fixes ETW provider and event without starting a collector");
        string manifest=EventSource.GenerateManifest(typeof(DailyStopEventSource),null,EventManifestOptions.Strict)??throw new Exception("Missing strict ETW manifest.");
        var manifestXml=System.Xml.Linq.XDocument.Parse(manifest);
        Check(manifestXml.Descendants().Any(e=>e.Name.LocalName=="keyword"&&(string?)e.Attribute("name")=="StopDiagnostics"&&(string?)e.Attribute("mask")=="0x1")&&manifestXml.Descendants().Any(e=>e.Name.LocalName=="event"&&(string?)e.Attribute("value")=="1"&&((string?)e.Attribute("keywords"))?.Split(' ').Contains("StopDiagnostics")==true),"strict ETW manifest defines keyword 0x1 and binds production event 1");

        using(var release=new ManualResetEventSlim())
        {
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var delivered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var publisher=new DailyStopPublisher(_=>{entered.TrySetResult();release.Wait();delivered.TrySetResult();});
            try
            {
                var first=new DailyStopTrace(Guid.NewGuid(),publisher.Enqueue);first.Record(DailyStopPhase.DriverStop,DailyStopResult.Begin);await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var copies=Enumerable.Range(0,20).Select(_=>new DailyStopTrace(Guid.NewGuid(),publisher.Enqueue)).ToArray();
                await Task.Run(()=>{foreach(var item in copies)item.Record(DailyStopPhase.StoppedPersist,DailyStopResult.End);}).WaitAsync(TimeSpan.FromSeconds(3));
                Check(publisher.Dropped>0&&copies.Any(t=>Snapshot(t).GetProperty("DroppedSnapshots").GetInt32()>0),"blocked collector cannot block producers; queue drops are bounded and explicit");
                Check(DailyStopTrace.Call(first,DailyStopPhase.DriverStop,()=>true),"control action still completes while collector is blocked");
            }
            finally{release.Set();}
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"stop-diag-"+Guid.NewGuid());Directory.CreateDirectory(root);
        const string owner="S-1-5-21-101-202-303-1001";
        var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="SECRET proxy name",Kind=ExperimentalProxyKind.Socks5,Ipv4="192.0.2.5",Port=1080};
        var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\SECRET\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
        byte[] Request(string operation,object payload)=>RoutingStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=Guid.NewGuid(),Operation=operation,Payload=JsonSerializer.SerializeToElement(payload,RoutingStore.Json)});
        try
        {
            foreach(string failure in new[]{"none","exit","stderr","dispose","unload","probe","latch","persist"})
            {
                string folder=Path.Combine(root,failure);Directory.CreateDirectory(folder);string path=Path.Combine(folder,"experiment.db");var store=RoutingStore.CreateOffline(path,owner);Guid run=Guid.NewGuid();store.WriteState(store.Read() with{State=ExperimentalRunState.Starting,RunId=run,SavedRevision=1,SavedConfiguration=config});
                WorkerRoutingRuntime? runtime=null;Worker? worker=null;var life=new Lifecycle{Failure=failure};var small=new System.Collections.Concurrent.ConcurrentQueue<DailyStopSignal>();
                runtime=new(life,(start,observe,_)=>
                {
                    var sidIdentity=new SecurityIdentifier(owner);byte[] sid=new byte[sidIdentity.BinaryLength];sidIdentity.GetBinaryForm(sid,0);var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
                    var p=new RoutePublication(run,start.InstanceId,Guid.NewGuid(),1,1,config,sid,new(77,88,12345,0),_=>app);store.PrepareStart(p);
                    var stage=new DriverRequest(DriverCommand.Stage,1,0,1,p.Policy,p.Token);store.Journal(p.Token,stage,DailyDriverWire.Encode(stage));var activate=new DriverRequest(DriverCommand.Activate,2,0,1);store.Journal(p.Token,activate,DailyDriverWire.Encode(activate));
                    worker=new Worker(p,observe,runtime!.StopDiagnostics!,failure);return Task.FromResult<IBrokerWorker>(worker);
                },store.VerifyReady,()=>
                {
                    var q=new QuiescenceTrace(Guid.NewGuid(),stopDiagnostic:runtime!.StopDiagnostics);
                    QuiescenceTrace.Call(q,QuiescencePhase.ExactSelfProcess,()=>{});
                    q.NativeResult(QuiescencePhase.MutexOpen,2);
                    QuiescenceTrace.Call(q,QuiescencePhase.DosMapping,()=>{if(failure=="probe")throw new Win32Exception(5,"SECRET path");});q.NativeResult(QuiescencePhase.DosMapping,2);
                    q.NativeResult(QuiescencePhase.WfpProvider,ExperimentalQuiescence.ProviderNotFound);
                    q.NativeResult(QuiescencePhase.WfpSublayer,ExperimentalQuiescence.SublayerNotFound);
                    foreach(var phase in new[]{QuiescencePhase.WfpCallout0,QuiescencePhase.WfpCallout1,QuiescencePhase.WfpCallout2,QuiescencePhase.WfpCallout3})q.NativeResult(phase,ExperimentalQuiescence.CalloutNotFound);
                },()=>new(77,88),store.VerifyTerminal,diagnosticsFactory:id=>new DailyStopTrace(id,signal:small.Enqueue));
                var identity=await runtime.StartAsync(run,1,config,null);life.Trace=runtime.StopDiagnostics;
                store.WriteState(store.Read() with{State=ExperimentalRunState.Running,ActiveConfiguration=config,ActiveSavedRevision=1,ActivePublicationId=identity.PublicationId,NativeRevision=1});
                var broker=new RoutingBroker(owner,store,runtime,true);
                Check(broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=run}),owner).Success,failure+": original Stop accepted");
                await worker!.Terminal.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(!broker.Pending.IsCompleted&&Has(runtime.StopDiagnostics!,"WorkerTerminal","Observed"),failure+": terminal receipt does not skip original process exit wait");
                if(failure=="latch")await Wait(()=>Has(runtime.StopDiagnostics!,"LatchedFailure","Fail"));
                FileStream? guard=null;try
                {
                    if(failure=="persist")guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    worker.Exit.SetResult(failure=="exit"?1:0);await broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                }
                finally{guard?.Dispose();}
                var d=runtime.StopDiagnostics!;var snapshot=Snapshot(d);
                Check(snapshot.GetProperty("RunId").GetGuid()==run&&Has(d,"WorkerProcessExit","Observed")&&Has(d,"WorkerPumpResult",failure is "exit" or "stderr"?"No":"Yes"),failure+": trace binds same run and actual fake exit/pump result");
                Check(!d.Snapshot().Contains("SECRET",StringComparison.Ordinal)&&!d.Snapshot().Contains("192.0.2.5",StringComparison.Ordinal),failure+": no proxy address, path, config or arbitrary error text emitted");
                if(failure=="none")
                {
                    Check(store.Read().State==ExperimentalRunState.Stopped&&Has(d,"StoppedPersist","End")&&Has(d,"DriverUnload","End"),"success separates cleanup and Stopped persistence");
                    Check(snapshot.GetProperty("ProbeResults").EnumerateArray().Any(e=>e.GetProperty("Probe").GetString()=="WfpCallout3"&&e.GetProperty("Code").GetInt32()==unchecked((int)ExperimentalQuiescence.CalloutNotFound)),"per-object independent WFP code survives in final snapshot");
                }
                else if(failure=="exit")Check(Has(d,"WorkerConfirmedExit","No")&&life.Stops==0&&Has(d,"UnknownPersist","End"),"nonzero original exit keeps intent/driver ownership unconfirmed without cleanup retry");
                else if(failure=="stderr")Check(snapshot.GetProperty("Milestones").EnumerateArray().Any(e=>e.GetProperty("Phase").GetString()=="WorkerProcessExit"&&e.GetProperty("Code").GetInt32()==0)&&snapshot.GetProperty("Milestones").EnumerateArray().Any(e=>e.GetProperty("Phase").GetString()=="WorkerPumpExit"&&e.GetProperty("Code").GetInt32()==1)&&life.Stops==0,"actual exit zero stays distinct from stderr-induced effective pump failure");
                else if(failure=="dispose")Check(Has(d,"IntentDelete","End")&&Has(d,"ProcessDispose","Fail")&&life.Stops==0,"deleted intent can coexist with later handle disposal failure");
                else if(failure=="unload")Check(Has(d,"DriverUnload","Fail")&&Has(d,"UnknownPersist","End"),"owned unload error stays distinct from confirmed worker exit");
                else if(failure=="probe")Check(snapshot.GetProperty("FirstFailure").GetProperty("Probe").GetString()=="DosMapping"&&Has(d,"UnknownPersist","End"),"individual release probe failure retains exact first phase/code");
                else if(failure=="latch")Check(Has(d,"CompletionResult","No")&&Has(d,"DriverUnload","End")&&Has(d,"UnknownPersist","End"),"prior failed latch survives successful original cleanup");
                else Check(Has(d,"StoppedPersist","Fail")&&!Has(d,"StoppedPersist","End"),"broker persistence failure is diagnostic failure, never successful persisted Stopped");
                Check(worker.SendCount==1&&life.Stops<2,failure+": diagnostics do not issue another Stop or unload");
                Check(small.All(e=>e.RunId==run)&&small.Any(e=>e.Kind==(failure=="persist"?3:2)&&e.Phase==(int)(failure is "none" or "persist"?DailyStopPhase.StoppedPersist:DailyStopPhase.UnknownPersist)),failure+": original controlled Stop produces same-run small persistence outcome");
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} DAILY STOP DIAGNOSTIC CHECKS PASSED; local SQLite and controlled worker/SCM/probe/collector boundaries only, no ETW session, process, device or network execution.");
    }
    private static async Task Wait(Func<bool> condition){using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(3));while(!condition())await Task.Delay(5,limit.Token);}
    private sealed class MessageBomb:IOException{public override string Message=>throw new Exception("SECRET must not inspect");}
    private sealed class Lifecycle:IBrokerRuntime
    {
        internal string Failure="";internal DailyStopTrace? Trace;internal int Stops;
        public Task<bool> HasUnknownExistingObjectsAsync()=>Task.FromResult(false);public Task LoadFreshDriverAsync()=>Task.CompletedTask;
        public Task UnloadOwnedDriverAsync()
        {
            Trace?.Record(DailyStopPhase.DriverOwnership,DailyStopResult.Yes);
            if(Failure=="unload")throw new Win32Exception(5,"SECRET unload");
            DailyStopTrace.Call(Trace,DailyStopPhase.DriverStop,()=>Stops++);return Task.CompletedTask;
        }
        public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start,Action<BrokerWorkerObservation> observe,CancellationToken token)=>throw new NotSupportedException();
    }
    private sealed class Worker(RoutePublication p,Action<BrokerWorkerObservation> observe,DailyStopTrace trace,string failure):IBrokerWorker
    {
        private readonly TaskCompletionSource first=new(TaskCreationOptions.RunContinuationsAsynchronously),completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Terminal=new(TaskCreationOptions.RunContinuationsAsynchronously);internal TaskCompletionSource<int> Exit=new(TaskCreationOptions.RunContinuationsAsynchronously);internal int SendCount;
        public Task FirstObservation=>first.Task;public Task Completion=>completion.Task;public bool ConfirmedNormalExit{get;private set;}
        private BrokerWorkerObservation Record(string kind)=>new(kind,p.RunId,1,kind=="ready",kind=="terminal",kind=="terminal",false,null,new(p.InstanceId,p.Token,1,12345));
        public Task AuthorizeStartAsync(Guid run,CancellationToken token){observe(Record("ready"));first.SetResult();return Task.CompletedTask;}
        public Task SendStopAsync(Guid run)
        {
            SendCount++;_=Monitor();if(failure=="latch")throw new IOException("SECRET stop write");return Task.CompletedTask;
        }
        private async Task Monitor()
        {
            try{ConfirmedNormalExit=await WorkerObservationPump.RunAsync(p.RunId,()=>Task.FromResult(Record("terminal")),message=>{observe(message);Terminal.TrySetResult();},()=>{},async()=>{int code=await Exit.Task;trace.Record(DailyStopPhase.WorkerProcessExit,DailyStopResult.Observed,code);if(failure=="stderr"){trace.Record(DailyStopPhase.WorkerStderr,DailyStopResult.No,1);return 1;}return code;},()=>{},true,true,trace);}
            finally{Terminal.TrySetResult();completion.TrySetResult();}
        }
        public async ValueTask DisposeAsync()
        {
            await Completion;DailyStopTrace.Call(trace,DailyStopPhase.IntentDelete,()=>{});
            DailyStopTrace.Call(trace,DailyStopPhase.ProcessDispose,()=>{if(failure=="dispose")throw new IOException("SECRET dispose path");});
        }
    }
}
