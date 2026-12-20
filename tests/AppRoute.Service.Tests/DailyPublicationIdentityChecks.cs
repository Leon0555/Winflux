using System.Text;
using System.Text.Json;
using System.Security.Principal;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyPublicationIdentityChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool refused=false;try{action();}catch(InvalidDataException){refused=true;}Check(refused,name);}
        const string owner="S-1-5-21-101-202-303-1001";
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"publication-identity-"+Guid.NewGuid());Directory.CreateDirectory(root);
        var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="original",Kind=ExperimentalProxyKind.Socks5,Ipv4="192.0.2.5",Port=1080};
        var configuration=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
        var draft=configuration with{Upstreams=[upstream with{Name="new draft",Port=1081}]};
        byte[] Request(string op,object payload)=>RoutingStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=Guid.NewGuid(),Operation=op,Payload=JsonSerializer.SerializeToElement(payload,RoutingStore.Json)});
        try
        {
            async Task<(RoutingStore Store,WorkerRoutingRuntime Runtime,Worker Worker,DailyRoutingState Initial)> Start(string name)
            {
                string folder=Path.Combine(root,name);Directory.CreateDirectory(folder);var store=RoutingStore.CreateOffline(Path.Combine(folder,"experiment.db"),owner);store.WriteState(store.Read() with{SavedRevision=1,SavedConfiguration=configuration});Worker? worker=null;
                var runtime=new WorkerRoutingRuntime(new Lifecycle(),(start,observe,_)=>
                {
                    var p=Publication(start.RunId,start.InstanceId,1,1,configuration,owner);store.PrepareStart(p);JournalFixture(store,p);
                    worker=new Worker(p,observe);return Task.FromResult<IBrokerWorker>(worker);
                },store.VerifyReady,()=>{},()=>new(77,88),store.VerifyTerminal);
                Guid run=Guid.NewGuid();store.WriteState(store.Read() with{State=ExperimentalRunState.Starting,RunId=run});
                var initialProof=await runtime.StartAsync(run,1,configuration,null).WaitAsync(TimeSpan.FromSeconds(3));
                Check(initialProof.RunId==run&&store.Read().State==ExperimentalRunState.Starting,"controlled runtime verifies persisted Starting; no transport or worker process is created");
                store.WriteState(store.Read() with{State=ExperimentalRunState.Running,ActiveSavedRevision=1,ActiveConfiguration=configuration,ActivePublicationId=initialProof.PublicationId,NativeRevision=1});
                Check(store.Read().State==ExperimentalRunState.Running&&runtime.NativeGateVerified,"controlled original worker callback verifies first publication");
                return(store,runtime,worker!,store.Read());
            }
            var scene=await Start("draft");var proof=scene.Worker.Identity;
            var rejected=scene.Initial with{SavedRevision=2,SavedConfiguration=draft,ApplyPhase=DailyApplyPhase.Rejected,ApplyOperationId=Guid.NewGuid()};scene.Store.WriteState(rejected);
            byte[] before=RoutingStore.Bytes(scene.Store.Read());scene.Worker.Ready();
            Check(scene.Runtime.NativeGateVerified&&before.SequenceEqual(RoutingStore.Bytes(scene.Store.Read())),"old confirmed publication heartbeat survives newer saved draft without mutating state");
            var attached=new RoutingBroker(owner,scene.Store,scene.Runtime,true);
            var publicState=RoutingStore.Parse<DailyRoutingState>(Encoding.UTF8.GetBytes(attached.Handle(Request("get_state",new{}),owner).Payload!.Value.GetRawText()));
            Check(publicState.State==ExperimentalRunState.Running&&publicState.SavedRevision==2&&publicState.ActiveSavedRevision==1&&publicState.ActivePublicationId==proof.PublicationId&&publicState.ActiveConfiguration!.Upstreams[0].Port==1080,"public state keeps new draft distinct from original active configuration");
            Check(attached.Handle(Request("apply",new DailyApplyPayload{RunId=proof.RunId,ExpectedSavedRevision=2,ExpectedActiveSavedRevision=1,ExpectedPublicationId=proof.PublicationId,Configuration=draft}),owner).Error?.Code=="online_apply_unvalidated"&&scene.Store.Read().SavedRevision==2,"formal Apply gate remains before any new dispatch/save");
            foreach(var invalid in new[]{proof with{RunId=Guid.NewGuid()},proof with{InstanceId=Guid.NewGuid()},proof with{PublicationId=Guid.NewGuid()},proof with{NativeRevision=2},proof with{SavedRevision=2},proof with{ListenerPort=12346}})
                Reject(()=>scene.Store.VerifyReady(invalid),"wrong run/instance/token/native/saved/listener proof remains rejected");
            var mismatchedConfig=rejected with{ActiveConfiguration=draft};scene.Store.WriteState(mismatchedConfig);Reject(()=>scene.Store.VerifyReady(proof),"active config must equal that publication journal, not latest saved draft");scene.Store.WriteState(rejected);
            scene.Worker.HoldExit=true;
            Check(attached.Handle(Request("stop",new ExperimentalStopPayload{RunId=proof.RunId}),owner).Success,"original run Stop accepted after draft advance");await scene.Worker.TerminalSeen.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!scene.Runtime.NativeGateVerified&&!scene.Runtime.Completion.IsCompleted&&scene.Store.Read().State==ExperimentalRunState.Unknown,"terminal closes health before original exit, without pretending cleanup is complete");
            scene.Worker.CompleteExit();await attached.Pending.WaitAsync(TimeSpan.FromSeconds(3));
            Check(scene.Store.Read().State==ExperimentalRunState.Stopped&&scene.Store.Read().ActivePublicationId is null&&scene.Worker.Terminals==1&&scene.Store.Read().SavedRevision==2&&scene.Store.Read().SavedConfiguration!.Upstreams[0].Port==1081,"retained original terminal completes Stop and preserves the newer saved draft");
            Check(!scene.Runtime.NativeGateVerified,"terminal observation cannot refresh forwarding health");
            Reject(()=>scene.Store.VerifyReady(proof),"stopped publication cannot become ready again from its old journal");

            var changed=await Start("stale");var oldProof=changed.Worker.Identity;var p2=Publication(oldProof.RunId,oldProof.InstanceId,2,2,draft,owner);
            var newer=changed.Initial with{SavedRevision=2,SavedConfiguration=draft,ActiveSavedRevision=2,ActiveConfiguration=draft,ActivePublicationId=p2.Token,NativeRevision=2};
            // Only persisted fixture rows: no native Stage/Apply call, transport or network exists.
            Guid fixtureRequest=Guid.NewGuid();changed.Store.Commit(fixtureRequest,"identity-fixture",new(){Version=new(3,0),RequestId=fixtureRequest,Success=true,Payload=JsonSerializer.SerializeToElement(new{},RoutingStore.Json)},newer,p2,changed.Initial);JournalFixture(changed.Store,p2);
            Reject(()=>changed.Store.VerifyReady(oldProof),"journalled old token cannot authorize a different current active publication");
            Reject(()=>changed.Store.VerifyTerminal(oldProof,oldProof),"retained terminal cannot bypass a different still-present active identity");
            var applying=newer with{State=ExperimentalRunState.Unknown,ActiveSavedRevision=null,ActiveConfiguration=null,ActivePublicationId=null,NativeRevision=null,ApplyPhase=DailyApplyPhase.Applying,ApplyOperationId=Guid.NewGuid()};changed.Store.WriteState(applying);
            var nextProof=new DailyRuntimeIdentity(p2.RunId,p2.InstanceId,p2.Token,p2.SavedRevision,(long)p2.NativeRevision,12345);
            Reject(()=>changed.Store.VerifyReady(nextProof),"matching latest saved candidate cannot bootstrap readiness during Applying");
            Reject(()=>changed.Store.VerifyReady(oldProof),"Applying without operation-bound proof cannot silently restore old active");
            Reject(()=>changed.Store.VerifyTerminal(oldProof,nextProof),"terminal requires exact runtime-retained original identity");
            changed.Store.VerifyTerminal(oldProof,oldProof);
            Check(changed.Store.Read().ActivePublicationId is null&&changed.Store.Read().ApplyPhase==DailyApplyPhase.Applying,"terminal-only evidence never publishes or repairs active state");
            changed.Store.WriteState(newer);
            Reject(changed.Worker.Ready,"real runtime observer latches stale old-token readiness as failed");
            Check(!changed.Runtime.NativeGateVerified,"old worker readiness cannot keep a newer public active healthy");
            var staleBroker=new RoutingBroker(owner,changed.Store,changed.Runtime,true);var response=staleBroker.Handle(Request("get_state",new{}),owner);var cleared=RoutingStore.Parse<DailyRoutingState>(Encoding.UTF8.GetBytes(response.Payload!.Value.GetRawText()));
            Check(cleared.State!=ExperimentalRunState.Running&&cleared.ActivePublicationId is null,"get_state clears active on original runtime identity loss instead of accepting stale token");await staleBroker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} PUBLICATION IDENTITY CHECKS PASSED; project-local SQLite and controlled original runtime callbacks only; no transport/Stage/SCM/process/network execution.");
    }
    private static RoutePublication Publication(Guid run,Guid instance,long saved,ulong native,DailyConfiguration config,string owner)
    {
        var identity=new SecurityIdentifier(owner);byte[] sid=new byte[identity.BinaryLength];identity.GetBinaryForm(sid,0);var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
        return new(run,instance,Guid.NewGuid(),native,saved,config,sid,new(77,88,12345,0),_=>app);
    }
    private static void JournalFixture(RoutingStore store,RoutePublication p)
    {
        var stage=new DriverRequest(DriverCommand.Stage,1,p.NativeRevision-1,p.NativeRevision,p.Policy,p.Token);store.Journal(p.Token,stage,DailyDriverWire.Encode(stage));var activate=new DriverRequest(DriverCommand.Activate,2,p.NativeRevision-1,p.NativeRevision);store.Journal(p.Token,activate,DailyDriverWire.Encode(activate));
    }
    private sealed class Lifecycle:IBrokerRuntime
    {
        public Task<bool> HasUnknownExistingObjectsAsync()=>Task.FromResult(false);public Task LoadFreshDriverAsync()=>Task.CompletedTask;public Task UnloadOwnedDriverAsync()=>Task.CompletedTask;
        public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start,Action<BrokerWorkerObservation> observe,CancellationToken stop)=>throw new NotSupportedException();
    }
    private sealed class Worker(RoutePublication p,Action<BrokerWorkerObservation> observe):IBrokerWorker
    {
        private readonly TaskCompletionSource first=new(TaskCreationOptions.RunContinuationsAsynchronously),exit=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool HoldExit;internal TaskCompletionSource TerminalSeen=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal DailyRuntimeIdentity Identity=>new(p.RunId,p.InstanceId,p.Token,p.SavedRevision,(long)p.NativeRevision,12345);internal int Terminals;
        public Task FirstObservation=>first.Task;public Task Completion=>exit.Task;public bool ConfirmedNormalExit{get;private set;}
        internal void Ready()=>observe(new("ready",p.RunId,(long)p.NativeRevision,true,false,false,false,null,new(p.InstanceId,p.Token,p.SavedRevision,12345)));
        public Task AuthorizeStartAsync(Guid run,CancellationToken stop){Ready();first.SetResult();return Task.CompletedTask;}
        public Task SendStopAsync(Guid run)
        {
            try{if(!exit.Task.IsCompleted){observe(new("terminal",p.RunId,(long)p.NativeRevision,false,true,true,false,null,new(p.InstanceId,p.Token,p.SavedRevision,12345)));Terminals++;ConfirmedNormalExit=true;}}
            finally{TerminalSeen.TrySetResult();if(!HoldExit)exit.TrySetResult();}return Task.CompletedTask;
        }
        internal void CompleteExit()=>exit.TrySetResult();
        public async ValueTask DisposeAsync()=>await Completion;
    }
}
