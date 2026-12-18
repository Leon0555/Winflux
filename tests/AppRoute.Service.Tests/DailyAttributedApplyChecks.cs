using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;
using Microsoft.Data.Sqlite;

internal static class DailyAttributedApplyChecks
{
    private const string Owner="S-1-5-21-101-202-303-1001";
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"attributed-apply-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            foreach(string scenario in new[]{"success","false","wrong-object","throw","unhealthy","health-lost","unknown","plain-empty","plain-wfp","stage-only","activate-only","both-wfp","run","instance","revision","token","configuration","ordinal_map","stage_template"})
            {
                using var f=new Fixture(Path.Combine(root,scenario),scenario.StartsWith("plain-",StringComparison.Ordinal));
                f.Runtime.BeforeResult=p=>
                {
                    if(scenario=="unhealthy")f.Runtime.Healthy=false;
                    if(scenario=="unknown")f.Runtime.Outcome=DailyPublishOutcome.Unknown;
                    if(scenario is "stage-only" or "activate-only" or "both-wfp" or "plain-wfp")
                    {
                        if(scenario!="activate-only"){var stage=new DriverRequest(DriverCommand.Stage,7,1,2,p.Policy,p.Token);f.Store.Journal(p.Token,stage,DailyDriverWire.Encode(stage));}
                        if(scenario!="stage-only"){var activate=new DriverRequest(DriverCommand.Activate,9,1,2);f.Store.Journal(p.Token,activate,DailyDriverWire.Encode(activate));}
                    }
                    if(scenario is "run" or "instance" or "revision" or "token" or "configuration" or "ordinal_map" or "stage_template")
                    {
                        using var db=f.Open();using var cmd=db.CreateCommand();cmd.CommandText=$"UPDATE daily_publications SET {scenario}=$value WHERE token=$token";
                        object value=scenario switch{"run" or "instance" or "token"=>Guid.NewGuid().ToString("D"),"revision"=>3L,"configuration"=>DailyStore.Bytes(f.Before.ActiveConfiguration),"ordinal_map"=>DailyStore.Bytes(Array.Empty<DailyOrdinal>()),_=>new byte[DailyDriverWire.StageBytes]};
                        cmd.Parameters.AddWithValue("$value",value);cmd.Parameters.AddWithValue("$token",p.Token.ToString("D"));cmd.ExecuteNonQuery();
                    }
                };
                f.Runtime.Prove=p=>
                {
                    if(scenario=="throw")throw new IOException("substitute proof failed");
                    if(scenario=="health-lost")f.Runtime.Healthy=false;
                    if(scenario=="wrong-object")return ReferenceEquals(p,new DailyPublication(p.RunId,p.InstanceId,p.Token,p.NativeRevision,p.SavedRevision,p.Configuration,f.Sid,new(77,88,12345,0),Fixture.Resolve));
                    return scenario!="false"&&ReferenceEquals(p,f.Runtime.Published);
                };
                var response=f.Apply();Check(response.Success,"ordinary broker accepts and saves original candidate: "+scenario);
                await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));var state=new DailyStore(f.Pathname,Owner).Read();bool success=scenario is "success" or "plain-wfp";
                Check((state.ApplyPhase==DailyApplyPhase.Confirmed)==success&&state.SavedRevision==2&&state.SavedConfiguration!.Upstreams[0].Port==1081,"only exact supported proof confirms; saved draft retained: "+scenario);
                if(success)Check(state.ActiveSavedRevision==2&&state.NativeRevision==2&&state.ActivePublicationId==f.Runtime.Published!.Token&&DailyStore.Bytes(state.ActiveConfiguration).SequenceEqual(DailyStore.Bytes(state.SavedConfiguration)),"independent SQLite readback binds complete active revision/configuration");
                else Check(state.ActivePublicationId is null,"failed or unknown proof invents no active identity: "+scenario);
                if(scenario is "success" or "false" or "wrong-object" or "throw" or "health-lost")Check(f.Runtime.ProofCalls==1&&f.Runtime.PublishReturned,"typed proof consumes exact object only after original publication returns");
                else Check(f.Runtime.ProofCalls==0,"unhealthy, unknown, mixed native, mismatched or legacy path cannot invoke attributed proof: "+scenario);
                if(scenario=="success")
                {
                    using var db=f.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT stage_request IS NULL AND activate_request IS NULL FROM daily_publications WHERE token=$token";cmd.Parameters.AddWithValue("$token",state.ActivePublicationId!.Value.ToString("D"));
                    Check(Convert.ToInt64(cmd.ExecuteScalar())==1,"attributed confirmation never fabricates native dispatch bytes");
                }
            }
            using(var f=new Fixture(Path.Combine(root,"stop"),false))
            {
                f.Runtime.Hold=true;Check(f.Apply().Success,"Stop race candidate accepted");await f.Runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var stopped=f.Broker.Handle(f.Request("stop",new ExperimentalStopPayload{RunId=f.Before.RunId!.Value}),Owner);f.Runtime.Release.TrySetResult();await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                Check(stopped.Success&&f.Store.Read().ApplyPhase!=DailyApplyPhase.Confirmed&&f.Runtime.ProofCalls==0,"Stop winning before original publication completes prevents attributed confirmation");
            }
            using(var f=new Fixture(Path.Combine(root,"startup"),false))
            {
                bool refused=false;try{f.Store.VerifyReady(new(f.Before.RunId!.Value,f.Instance,f.Before.ActivePublicationId!.Value,1,1,12345));}catch(InvalidDataException){refused=true;}
                Check(refused,"default startup readiness still requires real WFP dispatch evidence");
            }
            foreach(string mode in new[]{"stop-confirmed","stop-unconfirmed","shutdown-confirmed","shutdown-unconfirmed","initialize-confirmed","initialize-unconfirmed"})
            using(var f=new Fixture(Path.Combine(root,mode),false))
            {
                _=f.Apply();await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));var active=f.Store.Read();bool confirmed=mode.EndsWith("-confirmed",StringComparison.Ordinal);
                Check(active.ApplyPhase==DailyApplyPhase.Confirmed&&active.ApplyOperationId is not null,"running confirmed operation retains its result and ID before Stop");
                f.Runtime.StopVerified=confirmed;
                if(mode=="initialize-confirmed")
                {byte[] running=DailyStore.Bytes(active);await f.Broker.InitializeAsync();Check(running.SequenceEqual(DailyStore.Bytes(f.Store.Read())),"initial verification never clears Apply result while state is still Running");}
                if(mode.StartsWith("initialize",StringComparison.Ordinal))
                {
                    f.Store.WriteState(active with{State=ExperimentalRunState.Stopped,ActiveConfiguration=null,ActivePublicationId=null,ActiveSavedRevision=null,NativeRevision=null,ApplyPhase=DailyApplyPhase.Unknown});
                    var reopened=new DailyBroker(Owner,f.Store,f.Runtime,true);await reopened.InitializeAsync();
                }
                else if(mode.StartsWith("shutdown",StringComparison.Ordinal))await f.Broker.ShutdownAsync();
                else{var response=f.Broker.Handle(f.Request("stop",new ExperimentalStopPayload{RunId=active.RunId!.Value}),Owner);Check(response.Success,"ordinary Stop is accepted");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));}
                var stopped=new DailyStore(f.Pathname,Owner).Read();
                Check(confirmed?stopped is{State:ExperimentalRunState.Stopped,ApplyPhase:DailyApplyPhase.None,ApplyOperationId:null}:stopped is{State:ExperimentalRunState.Unknown,ApplyPhase:DailyApplyPhase.Unknown}&&stopped.ApplyOperationId==active.ApplyOperationId,"only verified stopped terminal clears completed Apply markers: "+mode);
                Check(stopped.RunId==active.RunId&&stopped.SavedRevision==active.SavedRevision&&DailyStore.Bytes(stopped.SavedConfiguration).SequenceEqual(DailyStore.Bytes(active.SavedConfiguration)),"Stop result preserves original RunId and saved revision/configuration: "+mode);
            }
            using(var f=new Fixture(Path.Combine(root,"saved-revision"),false))
            {
                f.Runtime.Hold=true;_ = f.Apply();await f.Runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));var candidate=f.Runtime.Prepared!;var pending=f.Store.Read();byte[] original=DailyStore.Bytes(pending);
                var wrong=new DailyPublication(candidate.RunId,candidate.InstanceId,candidate.Token,candidate.NativeRevision,1,candidate.Configuration,f.Sid,new(77,88,12345,0),Fixture.Resolve);bool refused=false;
                try{f.Store.CompleteApply(pending.ApplyOperationId!.Value,wrong,f.Before,DailyPublishOutcome.Observed,true,false,f.Runtime);}catch(InvalidDataException){refused=true;}
                Check(refused&&original.SequenceEqual(DailyStore.Bytes(f.Store.Read()))&&f.Runtime.ProofCalls==0,"matching wire template cannot hide a wrong saved revision or mutate pending state");
                f.Runtime.Release.TrySetResult();await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));Check(f.Store.Read().ApplyPhase==DailyApplyPhase.Confirmed,"original exact object still completes after wrong saved-revision proof is refused");
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} ATTRIBUTED APPLY CHECKS PASSED; actual broker/SQLite with substitute typed runtime proof; no socket/DNS/device/network.");
    }
    private sealed class Fixture:IDisposable
    {
        internal readonly string Pathname;internal readonly DailyStore Store;internal readonly DailyBroker Broker;internal readonly Runtime Runtime;internal readonly DailyRoutingState Before;internal readonly Guid Instance=Guid.NewGuid();internal readonly byte[] Sid;
        internal Fixture(string folder,bool plain)
        {
            Directory.CreateDirectory(folder);Pathname=Path.Combine(folder,"experiment.db");Store=DailyStore.CreateOffline(Pathname,Owner);var owner=new SecurityIdentifier(Owner);Sid=new byte[owner.BinaryLength];owner.GetBinaryForm(Sid,0);
            var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="A",Kind=ExperimentalProxyKind.Socks5,Ipv4="192.0.2.5",Port=1080};
            var configuration=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
            Guid run=Guid.NewGuid();Store.WriteState(Store.Read() with{State=ExperimentalRunState.Starting,RunId=run,SavedRevision=1,SavedConfiguration=configuration});var initial=new DailyPublication(run,Instance,Guid.NewGuid(),1,1,configuration,Sid,new(77,88,12345,0),Resolve);Store.PrepareStart(initial);
            Before=Store.Read() with{State=ExperimentalRunState.Running,ActiveConfiguration=configuration,ActiveSavedRevision=1,ActivePublicationId=initial.Token,NativeRevision=1};Store.WriteState(Before);
            Runtime=new(Sid,Instance);Broker=new(Owner,Store,plain?new Plain(Runtime):Runtime,true);
        }
        internal static DriverApplicationId Resolve(string path)=>DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
        internal SqliteConnection Open(){var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Pathname,Pooling=false}.ToString());db.Open();return db;}
        internal byte[] Request(string operation,object payload)=>DailyStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=Guid.NewGuid(),Operation=operation,Payload=JsonSerializer.SerializeToElement(payload,DailyStore.Json)});
        internal ExperimentalResponse Apply()=>Broker.Handle(Request("apply",new DailyApplyPayload{RunId=Before.RunId!.Value,ExpectedSavedRevision=1,ExpectedActiveSavedRevision=1,ExpectedPublicationId=Before.ActivePublicationId!.Value,Configuration=Before.SavedConfiguration! with{Upstreams=[Before.SavedConfiguration!.Upstreams[0] with{Port=1081}]}}),Owner);
        public void Dispose()=>Runtime.Release.TrySetResult();
    }
    private sealed class Runtime(byte[] sid,Guid instance):IDailyAttributedRuntime
    {
        internal bool Healthy=true,Hold,PublishReturned,StopVerified;internal int ProofCalls;internal DailyPublication? Prepared,Published;internal Action<DailyPublication>? BeforeResult;internal Func<DailyPublication,bool>? Prove;internal DailyPublishOutcome Outcome=DailyPublishOutcome.Observed;
        internal TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool NativeGateVerified=>Healthy;public bool IsNativeLinked=>true;public bool FormalApplyVerified=>true;public Task<bool> Completion=>Task.FromResult(false);
        public DailyPublication Prepare(DailyConfiguration c,DailyRoutingState before,long saved)=>Prepared=new(before.RunId!.Value,instance,Guid.NewGuid(),checked((ulong)before.NativeRevision!.Value+1),saved,c,sid,new(77,88,12345,0),Fixture.Resolve);
        public async Task<DailyPublishOutcome> PublishAsync(DailyPublication p,DailyRoutingState before,Func<bool> stop){Entered.TrySetResult();if(Hold)await Release.Task;BeforeResult?.Invoke(p);Published=p;PublishReturned=true;return Outcome;}
        public bool IsPublished(DailyPublication p){ProofCalls++;return Prove?.Invoke(p)??ReferenceEquals(p,Published);}
        public Task<bool> StopAsync(){Healthy=false;return Task.FromResult(StopVerified);}
        public Task<bool> VerifyStoppedAsync()=>Task.FromResult(StopVerified);
        public Task<DailyRuntimeIdentity> StartAsync(Guid run,long saved,DailyConfiguration c,int? duration)=>throw new NotSupportedException("No startup substitute in Apply-only fixture");
    }
    private sealed class Plain(Runtime runtime):IDailyRunRuntime
    {
        public bool NativeGateVerified=>runtime.NativeGateVerified;public bool IsNativeLinked=>true;public bool FormalApplyVerified=>true;public Task<bool> Completion=>runtime.Completion;
        public DailyPublication Prepare(DailyConfiguration c,DailyRoutingState b,long s)=>runtime.Prepare(c,b,s);
        public Task<DailyPublishOutcome> PublishAsync(DailyPublication p,DailyRoutingState b,Func<bool> stop)=>runtime.PublishAsync(p,b,stop);
        public Task<bool> StopAsync()=>runtime.StopAsync();public Task<bool> VerifyStoppedAsync()=>runtime.VerifyStoppedAsync();
        public Task<DailyRuntimeIdentity> StartAsync(Guid run,long saved,DailyConfiguration c,int? duration)=>runtime.StartAsync(run,saved,c,duration);
    }
}
