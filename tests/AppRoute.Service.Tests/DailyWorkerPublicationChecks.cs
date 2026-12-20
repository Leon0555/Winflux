using System.Buffers.Binary;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyWorkerPublicationChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool rejected=false;try{action();}catch(Exception e)when(e is InvalidDataException or InvalidOperationException){rejected=true;}Check(rejected,name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"worker-publish-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            using(var f=new Fixture(Path.Combine(root,"success")))
            {
                bool early=false;f.Native.BeforeActivate=()=>{early=f.Route(f.Candidate)==1081&&f.Route(f.Initial)==1080;};
                Task<DailyPublishReply> first=f.Publisher.Publish(f.Body);var result=await first;
                DailyWorkerPublication.ValidateReply(result,f.Command);
                Check(result.Outcome=="NativeReadback"&&result.RequestId==f.Command.RequestId&&result.OperationId==f.Command.Candidate.OperationId,"private reply correlates original request/operation and native readback");
                Check(early,"new candidate context is resolvable before Activate ack while old context keeps original upstream");
                Check(f.Publisher.Current?.Publication.Token==f.Candidate.Token&&f.Route(f.Initial)==1080&&f.Route(f.Candidate)==1081,"publication uses same original map and preserves old-generation route snapshot");
                Check(ReferenceEquals(first,f.Publisher.Publish(f.Body))&&f.Native.Commands.Count(c=>c==DriverCommand.Stage)==1&&f.Native.Commands.Count(c=>c==DriverCommand.Activate)==1,"identical replay returns cached original task without native redispatch");
                Check(f.Native.Disposals==0&&f.Pauses==0&&f.Store.Read().ApplyPhase==DailyApplyPhase.Applying&&f.Store.Read().ActivePublicationId is null,"internal readback does not dispose original session or publish product Confirmed state");
                using var input=new MemoryStream();using var output=new MemoryStream();await BrokerPrivateFrames.WriteAsync(input,f.Command);input.Position=0;
                await DailyPublicationFrames.HandleOnceAsync(input,output,f.Publisher.Publish);output.Position=0;var framed=await BrokerPrivateFrames.ReadAsync<DailyPublishReply>(output);
                Check(framed==result&&output.Length<=DailyWorkerPublication.MaximumReplyBytes+4,"existing private framing returns bounded correlated replay");
                string json=Encoding.UTF8.GetString(RoutingStore.Bytes(result));Check(!json.Contains("192.0.2.5",StringComparison.Ordinal)&&!json.Contains("Apps",StringComparison.Ordinal),"reply contains fixed outcome/identities/hash, no proxy address or executable path");
                Reject(()=>DailyWorkerPublication.ValidateReply(result with{RequestId=Guid.NewGuid()},f.Command),"wrong request response refused");
                Reject(()=>DailyWorkerPublication.ValidateReply(result with{OperationId=Guid.NewGuid()},f.Command),"wrong operation response refused");
                Reject(()=>DailyWorkerPublication.ValidateReply(result with{StageTemplateSha256=new string('0',64)},f.Command),"wrong template hash response refused");
                Reject(()=>DailyWorkerPublication.ValidateReply(result with{Outcome="arbitrary"},f.Command),"unrecognized private outcome refused");
                Reject(()=>f.Publisher.Publish(RoutingStore.Bytes(f.Command with{Candidate=f.Command.Candidate with{SavedRevision=3}})),"same request ID with changed content cannot redispatch");
            }
            foreach(uint mask in new[]{7u,15u})
            using(var f=new Fixture(Path.Combine(root,"pair-"+mask)))
            {
                f.Native.Mask=mask;var result=await f.Publisher.Publish(f.Body);
                Check(result.Outcome=="NativeReadback"&&f.Session.Capabilities==mask&&f.Route(f.Initial)==1080&&f.Route(f.Candidate)==1081,"exact legacy/new device pairing preserves same-run two-generation maps");
                var query=new DriverRequest(DriverCommand.Query,999);var wire=f.Native.Exchange(DailyDriverWire.Encode(query)).Output!;bool mismatch=false;
                try{DailyDriverWire.Decode(wire,query,mask==7?15u:7u);}catch(InvalidDataException){mismatch=true;}Check(mismatch,"formal and legacy exact decoders reject each other's masks");
                f.Native.Mask=mask==7?15u:7u;bool changed=false;try{f.Session.Query();}catch(InvalidDataException){changed=true;}Check(changed,"same session refuses capability upgrade or downgrade after first Query");
            }
            foreach(uint mask in new[]{3u,8u,31u})
            using(var f=new Fixture(Path.Combine(root,"unsupported-"+mask)))
            {f.Native.Mask=mask;var reply=await f.Publisher.Publish(f.Body);Check(reply.Outcome=="Unknown"&&!f.Native.Commands.Contains(DriverCommand.Stage)&&f.Session.Capabilities is null,"unsupported exact mask never dispatches mutation or claims pairing");}
            foreach(string fault in new[]{"none","lost-abort","wrong-stage","stop","changed-mask","old-mask","lost-activate","query-status"})
            using(var f=new Fixture(Path.Combine(root,"activate-refusal-"+fault)))
            {
                f.Native.Mask=fault=="old-mask"?7u:15u;f.Native.RefuseActivate=fault!="query-status";f.Native.RejectFinalQuery=fault=="query-status";f.Native.LoseAbortReply=fault=="lost-abort";f.Native.WrongRejectedStage=fault=="wrong-stage";f.Native.LoseActivateReply=fault=="lost-activate";
                if(fault=="stop")f.Native.BeforeActivate=f.Publisher.RequestStop;
                if(fault=="changed-mask")f.Native.BeforeActivate=()=>f.Native.Mask=7;
                var result=await f.Publisher.Publish(f.Body);int calls=f.Native.Commands.Count;
                Check(result.Outcome==(fault=="none"?"RejectedUnchanged":"Unknown")&&f.Route(f.Initial)==1080&&f.Store.Read().SavedRevision==2,"only proven formal rejection restores old route while saved draft survives");
                Check(f.Native.Commands.Count(c=>c==DriverCommand.Abort)==(fault is "none" or "lost-abort"?1:0)&&!f.Native.Commands.Contains(DriverCommand.Stop),"Abort dispatch is one-shot only for exact known formal staged candidate and no Stop winner");
                Check(await f.Publisher.Publish(f.Body)==result&&f.Native.Commands.Count==calls,"rejected or unknown replay never repeats Activate or Abort");
                if(fault=="none")
                {
                    Check(f.Session.Query() is{Revision:1,StagedRevision:0,Capabilities:15}&&!f.Publisher.Quarantined&&f.Pauses==0,"independent Query confirms old active and empty stage after safe Abort");
                    Check(f.Session.StopConfirmed(1,f.Initial.Token).State==ExperimentalDriverState.Stopped,"rejected candidate cleanup leaves ordinary one-shot Stop on the old active generation");
                }
            }
            foreach(uint status in new[]{0xC000009Au,0x80000011u,0xC000000Du})
            using(var f=new Fixture(Path.Combine(root,"rejection-status-"+status)))
            {
                f.Native.Mask=15;f.Native.RefuseActivate=true;f.Native.RejectStatus=status;f.Native.ClearStageOnReject=status==0xC000000D;var result=await f.Publisher.Publish(f.Body);bool known=status!=0xC000000D;
                Check(result.Outcome==(known?"RejectedUnchanged":"Unknown")&&f.Native.Commands.Count(c=>c==DriverCommand.Abort)==(known?1:0),"only phase-approved formal rejection statuses permit known-stage Abort; other status stays Unknown");
            }
            using(var f=new Fixture(Path.Combine(root,"stop-before")))
            {
                f.Publisher.RequestStop();var result=await f.Publisher.Publish(f.Body);
                Check(result.Outcome=="StopPending"&&f.Native.Commands.Count==0,"Stop before execution vetoes all native operations without claiming stopped");
                Check(f.Native.Disposals==0,"Stop latch does not close original transport");
            }
            using(var f=new Fixture(Path.Combine(root,"pending")))
            using(var gate=new ManualResetEventSlim())
            {
                f.Native.StageGate=gate;Task<DailyPublishReply>? owner=null;using var input=new MemoryStream();using var output=new MemoryStream();await BrokerPrivateFrames.WriteAsync(input,f.Command);input.Position=0;
                var endpoint=DailyPublicationFrames.HandleOnceAsync(input,output,body=>owner=Task.Run(()=>f.Publisher.Publish(body)),TimeSpan.FromMilliseconds(30));
                await f.Native.StageEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));await endpoint.WaitAsync(TimeSpan.FromSeconds(3));output.Position=0;
                var pending=await BrokerPrivateFrames.ReadAsync<DailyPublishReply>(output);
                Check(pending.Outcome=="Pending"&&owner is{IsCompleted:false}&&f.Native.Disposals==0,"reply observation deadline retains original pending Stage/session");
                var same=f.Publisher.Publish(f.Body);Check(!same.IsCompleted&&ReferenceEquals(same,f.Publisher.Publish(f.Body)),"duplicate while pending observes same original task");
                Reject(()=>f.Publisher.Publish(RoutingStore.Bytes(f.Command with{RequestId=Guid.NewGuid()})),"second in-flight command cannot overlap original native operation");
                f.Publisher.RequestStop();Check(!owner!.IsCompleted&&f.Route(f.Initial)==1080,"Stop is latched independently while original native call/map remains retained");
                gate.Set();var final=await owner.WaitAsync(TimeSpan.FromSeconds(3));
                Check(final.Outcome=="StopPending"&&!f.Native.Commands.Contains(DriverCommand.Activate)&&!f.Native.Commands.Contains(DriverCommand.Stop)&&f.Publisher.Quarantined,"post-Stage Stop vetoes Activate and preserves unresolved staged boundary without speculative Stop");
                Check(f.Native.Disposals==0&&f.Pauses==1,"uncertain/veto path pauses admission without releasing original resources");
            }
            using(var f=new Fixture(Path.Combine(root,"stop-activate")))
            using(var gate=new ManualResetEventSlim())
            {
                f.Native.ActivateGate=gate;var task=Task.Run(()=>f.Publisher.Publish(f.Body));await f.Native.ActivateEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Publisher.RequestStop();
                Check(!task.IsCompleted&&f.Native.Disposals==0,"Stop after activation admission cannot cancel original Activate");gate.Set();var result=await task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(result.Outcome=="StopPending"&&f.Publisher.Current?.Publication.Token==f.Candidate.Token&&f.Native.Commands.Count(c=>c==DriverCommand.Activate)==1,"completed in-flight activation retains actual new tuple for original owner Stop");
            }
            using(var f=new Fixture(Path.Combine(root,"refused")))
            {
                f.Native.RefuseStage=true;var result=await f.Publisher.Publish(f.Body);
                Check(result.Outcome=="RejectedUnchanged"&&!f.Publisher.Quarantined&&f.Pauses==0&&f.Route(f.Initial)==1080,"definite Stage refusal plus unchanged tuple preserves original route");
                Check(f.Store.Read().SavedRevision==2&&f.Store.Read().ApplyPhase==DailyApplyPhase.Applying,"private rejection does not rewrite saved draft or broker operation state");
            }
            using(var f=new Fixture(Path.Combine(root,"unknown")))
            {
                f.Native.LoseActivateReply=true;var result=await f.Publisher.Publish(f.Body);int calls=f.Native.Commands.Count;
                Check(result.Outcome=="Unknown"&&f.Publisher.Quarantined&&f.Pauses==1&&f.Native.Disposals==0,"lost Activate reply quarantines with retained original transport and maps");
                Check(f.Route(f.Initial)==1080&&f.Route(f.Candidate)==1081,"unknown commit retains old and armed candidate maps without assigning public active");
                var observed=f.Session.Reconcile();Check(observed.Kind==DriverReconciliationKind.RequestedStateObserved&&f.Publisher.Quarantined,"readback after lost reply is observation only, never unquarantines publication");
                Check((await f.Publisher.Publish(f.Body))==result&&f.Native.Commands.Count==calls+1,"unknown replay does not retry Stage/Activate");
                Check((await f.Publisher.Publish(RoutingStore.Bytes(f.Command with{RequestId=Guid.NewGuid()}))).Outcome=="Unknown"&&f.Native.Commands.Count==calls+1,"new request cannot escape original uncertainty");
            }
            using(var f=new Fixture(Path.Combine(root,"write-loss")))
            {
                using var input=new MemoryStream();await BrokerPrivateFrames.WriteAsync(input,f.Command);input.Position=0;bool lost=false;
                try{await DailyPublicationFrames.HandleOnceAsync(input,new FailedOutput(),f.Publisher.Publish);}catch(IOException){lost=true;}
                int calls=f.Native.Commands.Count;var replay=await f.Publisher.Publish(f.Body);
                Check(lost&&replay.Outcome=="NativeReadback"&&f.Native.Commands.Count==calls&&f.Native.Disposals==0,"response output failure cannot cancel known original result or cause redispatch");
            }
            using(var f=new Fixture(Path.Combine(root,"capacity")))
            {
                for(int i=0;i<DailyWorkerPublication.Capacity;i++)await f.Publisher.Publish(RoutingStore.Bytes(f.Command with{RequestId=Guid.NewGuid(),Candidate=f.Command.Candidate with{OperationId=Guid.NewGuid()}}));
                Reject(()=>f.Publisher.Publish(RoutingStore.Bytes(f.Command with{RequestId=Guid.NewGuid()})),"private reply ledger is bounded and does not evict original requests");
                Check(f.Native.Commands.Count==0,"invalid prepared commands never touch native control");
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} ORIGINAL WORKER PUBLICATION CHECKS PASSED; fake original native transport, private memory frames and local SQLite; no device/SCM/VM/WFP or external network.");
    }
    private sealed class Fixture:IDisposable
    {
        internal readonly RoutingStore Store;internal readonly RoutePublications Maps;internal readonly RoutePublication Initial,Candidate;internal readonly Native Native;internal readonly DailyDriverSession Session;internal readonly DailyWorkerPublication Publisher;internal readonly DailyPublishCommand Command;internal byte[] Body=>RoutingStore.Bytes(Command);internal int Pauses;
        internal Fixture(string folder)
        {
            Directory.CreateDirectory(folder);const string owner="S-1-5-21-101-202-303-1001";var identity=new SecurityIdentifier(owner);byte[] sid=new byte[identity.BinaryLength];identity.GetBinaryForm(sid,0);var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));var binding=new DriverRelayBinding(77,88,12345,0);
            var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="A",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="192.0.2.5",Port=1080};
            var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
            Guid run=Guid.NewGuid(),instance=Guid.NewGuid();Store=RoutingStore.CreateOffline(Path.Combine(folder,"experiment.db"),owner);Store.WriteState(Store.Read() with{State=ExperimentalRunState.Starting,RunId=run,SavedRevision=1,SavedConfiguration=config});Maps=new(run,instance);Initial=Maps.Prepare(config,sid,binding,1,1,_=>app);Store.PrepareStart(Initial);
            var stage=new DriverRequest(DriverCommand.Stage,1,0,1,Initial.Policy,Initial.Token);Store.Journal(Initial.Token,stage,DailyDriverWire.Encode(stage));var activate=new DriverRequest(DriverCommand.Activate,2,0,1);Store.Journal(Initial.Token,activate,DailyDriverWire.Encode(activate));Maps.Published(Initial);
            var before=Store.Read() with{State=ExperimentalRunState.Running,ActiveConfiguration=config,ActiveSavedRevision=1,ActivePublicationId=Initial.Token,NativeRevision=1};Store.WriteState(before);
            var draft=config with{Upstreams=[upstream with{Port=1081}]};Candidate=new(run,instance,Guid.NewGuid(),2,2,draft,sid,binding,_=>app);Guid operation=Guid.NewGuid(),id=Guid.NewGuid();
            Store.Commit(id,"worker-publication-fixture",new(){Version=new(3,0),RequestId=id,Success=true,Payload=JsonSerializer.SerializeToElement(new{},RoutingStore.Json)},before with{State=ExperimentalRunState.Unknown,SavedRevision=2,SavedConfiguration=draft,ActiveConfiguration=null,ActiveSavedRevision=null,ActivePublicationId=null,NativeRevision=null,ApplyPhase=DailyApplyPhase.Applying,ApplyOperationId=operation},Candidate,before);
            Native=new(Initial.Token);Guid selected=Guid.Empty;Session=new(Native,(request,bytes)=>{if(request.Command is DriverCommand.Stage or DriverCommand.Activate)Store.Journal(selected,request,bytes);});
            Publisher=new(new(Maps,Store,sid,binding,_=>app,()=>{}),Maps,Session,()=>{},p=>selected=p.Token,()=>Pauses++);Command=new(DailyPublishCommand.CurrentSchema,Guid.NewGuid(),DailyPrepareRequest.From(Candidate,operation,Initial.Token));
        }
        internal int Route(RoutePublication p)=>Maps.Resolve(p.RunId,p.InstanceId,new(p.Token,p.NativeRevision,0,new(1,999,new(System.Net.IPAddress.Parse("203.0.113.7"),443)))).Upstream.Port;
        public void Dispose(){Native.StageGate?.Set();Native.ActivateGate?.Set();Session.Dispose();}
    }
    private sealed class Native(Guid original):IExperimentalDriverTransport
    {
        private ulong active=1,staged;private Guid token=original,candidate;private bool stopped;
        internal bool RefuseStage,LoseActivateReply,RefuseActivate,LoseAbortReply,WrongRejectedStage,RejectFinalQuery,ClearStageOnReject;internal uint Mask=7,RejectStatus=0xC00000BB;internal int Disposals;internal List<DriverCommand> Commands=[];internal ManualResetEventSlim? StageGate,ActivateGate;internal Action? BeforeActivate;
        internal TaskCompletionSource StageEntered=new(TaskCreationOptions.RunContinuationsAsynchronously),ActivateEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DriverTransportResult Exchange(byte[] request)
        {
            var command=(DriverCommand)BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(12));Commands.Add(command);uint status=0;
            if(command==DriverCommand.Stage){StageEntered.TrySetResult();StageGate?.Wait();if(RefuseStage)status=0xC000000D;else{staged=BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(32));candidate=DailyDriverWire.ReadToken(request.AsSpan(33176));}}
            if(command==DriverCommand.Activate){BeforeActivate?.Invoke();ActivateEntered.TrySetResult();ActivateGate?.Wait();if(RefuseActivate){status=RejectStatus;if(WrongRejectedStage)candidate=Guid.NewGuid();if(ClearStageOnReject){staged=0;candidate=Guid.Empty;}}else{active=staged;token=candidate;staged=0;candidate=Guid.Empty;}if(LoseActivateReply)return new(false,31,[],0);}
            if(command==DriverCommand.Abort){staged=0;candidate=Guid.Empty;if(LoseAbortReply)return new(false,31,[],0);}
            if(command==DriverCommand.Stop){stopped=true;staged=0;candidate=Guid.Empty;}
            if(command==DriverCommand.Query&&active==2&&RejectFinalQuery)status=0xC00000BB;
            byte[] reply=new byte[104];request.AsSpan(0,48).CopyTo(reply);BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8),104);BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(32),active);reply.AsSpan(40,8).Clear();BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(48),status);BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(52),stopped?3u:2u);BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(56),Mask);BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(64),staged);DailyDriverWire.TokenBytes(token).CopyTo(reply,72);DailyDriverWire.TokenBytes(candidate).CopyTo(reply,88);return new(true,0,reply,104);
        }
        public void Dispose()=>Disposals++;
    }
    private sealed class FailedOutput:MemoryStream
    {public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancellationToken=default)=>ValueTask.FromException(new IOException("controlled output loss"));}
}
