using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyApplyIntegrationChecks
{
    private const string Owner="S-1-5-21-101-202-303-1001";
    internal static async Task RunAsync(bool capture=false,bool remote=false)
    {
        capture|=remote;
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"apply-chain-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            foreach(string scenario in capture?new[]{"confirmed","unknown"}:new[]{"confirmed","unknown","port","rejected","disabled","activate-rejected"})
            {
                bool unknown=scenario=="unknown",port=scenario=="port",stageRefused=scenario is "rejected" or "activate-rejected",formal=!capture&&scenario is "confirmed" or "activate-rejected" or "unknown";
                using var a=new TcpListener(IPAddress.Loopback,0);using var b=new TcpListener(IPAddress.Loopback,0);using var c=new TcpListener(IPAddress.Loopback,0);a.Start();b.Start();c.Start();
                string folder=Path.Combine(root,scenario);Directory.CreateDirectory(folder);string path=Path.Combine(folder,"experiment.db");
                var store=RoutingStore.CreateOffline(path,Owner);var upstreamA=Upstream("A",a,ExperimentalProxyKind.HttpConnect) with{Ipv4="localhost"};var upstreamB=Upstream("B",b,ExperimentalProxyKind.Socks5);var upstreamC=Upstream("C",c,ExperimentalProxyKind.HttpConnect);
                var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstreamA,upstreamB,upstreamC],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstreamA.Id},new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\c.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstreamC.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
                store.WriteState(store.Read() with{SavedRevision=1,SavedConfiguration=config});
                var recent=capture?new RecentConnections():null;
                var lifecycle=new Lifecycle();Worker? worker=null;
                var runtime=new WorkerRoutingRuntime(lifecycle,(start,observe,_)=>{worker=new(start,store,observe,remote?null:recent,remote,formal?15u:7u);return Task.FromResult<IBrokerWorker>(worker);},store.VerifyReady,()=>{if(worker is null||!worker.ConfirmedNormalExit||!worker.Native.Disposed||worker.Host.OpenSocketCount!=0)throw new InvalidDataException();},()=>new(50,100),store.VerifyTerminal,publications:new(store,Owner,Resolve),recent:remote?recent:null);
                var broker=new RoutingBroker(Owner,store,formal?runtime:new DailyExpectedPublicationChecks.ControlledAdapter(runtime),recent:recent);
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));var token=deadline.Token;var servers=new List<Task>();
                try
                {
                    Check(broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),Owner).Success,"ordinary v3 Start accepted by actual broker/runtime/store");await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
                    var initial=Read(broker);var host=worker!.Host;int listener=host.ListenerEndpoint!.Port;
                    Check(initial.State==ExperimentalRunState.Running&&initial.NativeRevision==1&&worker.Authorizations==1&&worker.Opens==1,"actual worker authorization/reader/host yields first persisted original identity");
                    servers.Add(DailyWorkerChannelChecks.Echo(a,false,(byte)'A',token));servers.Add(DailyWorkerChannelChecks.Echo(c,false,(byte)'C',token));
                    using var oldA=await Connect(worker,0,token);byte oldMarker=await Marker(oldA,token);using var otherC=await Connect(worker,1,token);
                    Check(oldMarker=='A'&&await Marker(otherC,token)=='C',"two independent rules establish real local HTTP CONNECT relays through A and C");
                    if(remote)await WaitCapture(broker,2);
                    var firstCapture=capture?Connections(broker):null;
                    if(capture)Check(firstCapture!.Availability==DailyConnectionAvailability.Available&&firstCapture.Connections.Count==2&&firstCapture.Connections.Any(r=>r.UpstreamId==upstreamA.Id)&&firstCapture.Connections.Any(r=>r.UpstreamId==upstreamC.Id),"original relay handshake source yields two real first-generation identities via v3 query");
                    var changed=scenario=="disabled"?config with{Rules=[config.Rules[0] with{Enabled=false},config.Rules[1]]}:port?config with{Upstreams=config.Upstreams.Select(p=>p.Id==upstreamA.Id?p with{Port=upstreamB.Port}:p).ToArray()}:config with{Rules=[config.Rules[0] with{UpstreamId=upstreamB.Id},config.Rules[1]]};
                    byte[] invalid=Apply(initial,changed,Guid.NewGuid());var bytesBefore=RoutingStore.Bytes(store.Read());
                    Check(broker.Handle(invalid,Owner).Error?.Code=="revision_conflict"&&bytesBefore.SequenceEqual(RoutingStore.Bytes(store.Read()))&&worker.Native.Activations==1,"ordinary stale Apply is rejected before saved/native mutation");
                    if(port||stageRefused)
                    {
                        var malformed=changed with{Upstreams=changed.Upstreams.Select(p=>p.Id==upstreamA.Id?p with{Port=0}:p).ToArray()};
                        Check(broker.Handle(Apply(initial,malformed),Owner).Error?.Code=="invalid_request"&&bytesBefore.SequenceEqual(RoutingStore.Bytes(store.Read()))&&worker.Sends==0,"invalid endpoint leaves saved/active bytes unchanged and never dispatches the local draft");
                    }
                    await Roundtrip(oldA,11,token);await Roundtrip(otherC,12,token);Check(host.RelayGateOpen,"rejected update leaves old routes and original sockets usable");
                    var nativeGuard=new RoutingBroker(Owner,store,runtime,true);
                    Check(formal?runtime.FormalApplyVerified&&worker.Native.Mask==15:nativeGuard.Handle(Apply(initial,changed),Owner).Error?.Code=="online_apply_unvalidated"&&worker.Native.Activations==1,"ordinary native broker uses verified exact15 branch while legacy remains gated");
                    worker.Native.LoseSecondActivate=unknown;worker.Native.RejectSecondStage=scenario=="rejected";worker.Native.RejectSecondActivate=scenario=="activate-rejected";byte[] request=Apply(initial,changed);var receipt=broker.Handle(request,Owner);
                    Check(receipt.Success&&RoutingStore.Bytes(receipt).SequenceEqual(RoutingStore.Bytes(broker.Handle(request,Owner))),"ordinary v3 Apply receipt is persisted and replayed through real coordinator");
                    var accepted=RoutingStore.Parse<DailyApplyAccepted>(Encoding.UTF8.GetBytes(receipt.Payload!.Value.GetRawText()));await broker.Pending.WaitAsync(TimeSpan.FromSeconds(6));
                    var state=Read(broker);var independent=new RoutingStore(path,Owner).Read();
                    Check(worker.Sends==1&&worker.Opens==1&&host.ListenerEndpoint!.Port==listener&&worker.Native.Threads.Distinct().Count()==1,"Apply uses one private send, original listener/device and same native control thread");
                    Check(state.RunId==initial.RunId&&state.ApplyOperationId==accepted.OperationId&&RoutingStore.Bytes(state).SequenceEqual(RoutingStore.Bytes(independent)),"same-run operation and full result independently read from new SQLite connection");
                    if(stageRefused)
                    {
                        Check(state.State==ExperimentalRunState.Running&&state.ApplyPhase==DailyApplyPhase.Rejected&&state.SavedRevision==2&&state.ActivePublicationId==initial.ActivePublicationId&&state.ActiveSavedRevision==1&&state.NativeRevision==1&&RoutingStore.Bytes(state.SavedConfiguration).SequenceEqual(RoutingStore.Bytes(changed))&&RoutingStore.Bytes(state.ActiveConfiguration).SequenceEqual(RoutingStore.Bytes(config)),"correlated refusal plus fresh original ready restores old active identity while preserving accepted saved edits");
                        servers.Add(DailyWorkerChannelChecks.Echo(a,false,(byte)'A',token));servers.Add(DailyWorkerChannelChecks.Echo(c,false,(byte)'C',token));
                        using var stillA=await Connect(worker,0,token);using var stillC=await Connect(worker,1,token);
                        Check(await Marker(stillA,token)=='A'&&await Marker(stillC,token)=='C'&&!b.Pending()&&worker.Native.Activations==1,"first new connections after explicit rejection keep A and C with no candidate B fallback");
                        await Roundtrip(oldA,41,token);await Roundtrip(otherC,42,token);await Roundtrip(stillA,43,token);await Roundtrip(stillC,44,token);
                        Check(runtime.NativeGateVerified&&host.RelayGateOpen,"rejected candidate preserves original relay admission and proven current health");
                        if(formal)Check(worker.Native.Aborts==1&&runtime.FormalApplyVerified,"formal Activate refusal safely aborts once then restores original worker heartbeat and admission");
                        await broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));Check(new RoutingStore(path,Owner).Read().State==ExperimentalRunState.Stopped&&worker.Native.StopRevision==1&&lifecycle.Unloads==1,"definite rejection stops original active generation without adopting rejected candidate");
                    }
                    else if(scenario=="disabled")
                    {
                        Check(state.State==ExperimentalRunState.Running&&state.ApplyPhase==DailyApplyPhase.Confirmed&&state.NativeRevision==2&&state.ActiveSavedRevision==2&&!state.ActiveConfiguration!.Rules[0].Enabled&&host.RoutePublication!.Ordinals is[{Ordinal:0}]&&host.RoutePublication.Ordinals[0].RuleId==config.Rules[1].Id,"disabling first application confirms the filtered second-generation rule map");
                        servers.Add(DailyWorkerChannelChecks.Echo(c,false,(byte)'C',token));using var freshC=await Connect(worker,0,token);
                        Check(await Marker(freshC,token)=='C',"remaining application's new redirected connection uses compacted ordinal zero");
                        await Roundtrip(oldA,51,token);await Roundtrip(otherC,52,token);await Roundtrip(freshC,53,token);
                        Check(host.RelayGateOpen&&runtime.NativeGateVerified&&host.TrackedSocketCount==7,"old A/C and new C remain owned and usable after A is disabled");
                        await broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        Check(new RoutingStore(path,Owner).Read().State==ExperimentalRunState.Stopped&&worker.ConfirmedNormalExit&&worker.Native.StopRevision==2&&lifecycle.Unloads==1,"disabled-rule second generation preserves original terminal/exit/unload and Stopped guarantees");
                    }
                    else if(!unknown)
                    {
                        Check(state.State==ExperimentalRunState.Running&&state.ApplyPhase==DailyApplyPhase.Confirmed&&state.NativeRevision==2&&state.ActiveSavedRevision==2&&state.ActivePublicationId==host.RoutePublication!.Token,"real reply/router plus ready confirms exact second-generation native/saved/publication identity");
                        // No changed-app connection is started between Apply and this confirmed readback.
                        servers.Add(DailyWorkerChannelChecks.Echo(b,!port,(byte)'B',token));using var freshB=await Connect(worker,0,token);
                        Check(await Marker(freshB,token)=='B',port?"first new connection uses changed port under the same upstream ID and HTTP CONNECT protocol":"first changed-app connection after confirmed readback uses B through original SOCKS5 connector");
                        if(port)Check(state.ActiveConfiguration!.Rules.SequenceEqual(config.Rules)&&state.ActiveConfiguration.Upstreams[0].Id==upstreamA.Id&&state.ActiveConfiguration.Upstreams[0].Port==upstreamB.Port,"port-only Apply preserves stable upstream/rule IDs and publishes the changed endpoint");
                        await Roundtrip(oldA,21,token);await Roundtrip(otherC,22,token);await Roundtrip(freshB,23,token);
                        Check(host.TrackedSocketCount==7,"old A, unaffected C and new B relay pairs stay owned by same listener registry");
                        servers.Add(DailyWorkerChannelChecks.Echo(c,false,(byte)'C',token));using var freshC=await Connect(worker,1,token);
                        Check(await Marker(freshC,token)=='C',"new unaffected-app connection still selects C after same publication");await Roundtrip(freshC,24,token);
                        Check(host.TrackedSocketCount==9&&runtime.NativeGateVerified,"four real loopback tunnels coexist after confirmed Apply");
                        if(capture)
                        {
                            if(remote)await WaitCapture(broker,4);
                            var snapshot=Connections(broker);
                            Check(DailyRoutingValidation.IsValidConnectionsResult(snapshot)&&snapshot.Connections.Count==4&&snapshot.Connections.All(r=>r.RunId==initial.RunId&&r.Outcome==DailyConnectionOutcome.Succeeded),"both real publication generations produce contract-valid success records");
                            Check(snapshot.Connections.Any(r=>r.RuleId==config.Rules[0].Id&&r.Executable==config.Rules[0].Executable&&r.UpstreamId==upstreamA.Id)&&snapshot.Connections.Any(r=>r.RuleId==config.Rules[0].Id&&r.Executable==config.Rules[0].Executable&&r.UpstreamId==upstreamB.Id),"old A and new B identity come from each frozen route rather than current saved mapping");
                            var rejected=RejectSocks(b,token);servers.Add(rejected);using(var failed=await Connect(worker,0,token))
                            {try{if(await failed.GetStream().ReadAsync(new byte[1],token)!=0)throw new InvalidDataException();}catch(IOException e)when(e.InnerException is SocketException{SocketErrorCode:SocketError.ConnectionReset}){}}
                            await rejected.WaitAsync(TimeSpan.FromSeconds(3));if(remote)await WaitCapture(broker,5);snapshot=Connections(broker);
                            Check(snapshot.Connections.Count==5&&snapshot.Connections[0].Outcome==DailyConnectionOutcome.Failed&&snapshot.Connections[0].ReasonCode=="relay_connect_failed"&&snapshot.Connections[0].UpstreamId==upstreamB.Id,"real rejected upstream handshake emits one failure with same second-generation attribution");
                            var onlyA=Connections(broker,config.Rules[0].Id,upstreamA.Id,1);var none=Connections(broker,null,Guid.NewGuid(),1);
                            Check(onlyA.Connections.Count==1&&onlyA.ThroughSequence==snapshot.ThroughSequence&&none.Connections.Count==0&&none.ThroughSequence==snapshot.ThroughSequence,"rule/upstream filters and limit retain global query watermark");
                            Check(!Encoding.UTF8.GetString(RoutingStore.Bytes(snapshot)).Contains("203.0.113.7",StringComparison.Ordinal),"record payload contains no destination or relay bytes");
                            var stateBeforeClear=RoutingStore.Bytes(store.Read());byte[] clear=Request("clear_connections",new DailyClearConnectionsPayload(firstCapture!.Epoch,firstCapture.ThroughSequence));var cleared=broker.Handle(clear,Owner);
                            Check(cleared.Success&&Connections(broker).Connections.Count==3,"clear removes only records through first-generation query watermark");
                            servers.Add(DailyWorkerChannelChecks.Echo(c,false,(byte)'C',token));using var newest=await Connect(worker,1,token);Check(await Marker(newest,token)=='C',"traffic and capture continue after clear");
                            if(remote)await WaitCapture(broker,4);
                            var replay=broker.Handle(clear,Owner);var another=broker.Handle(Request("clear_connections",new DailyClearConnectionsPayload(firstCapture.Epoch,firstCapture.ThroughSequence)),Owner);
                            Check(RoutingStore.Bytes(cleared).SequenceEqual(RoutingStore.Bytes(replay))&&another.Success&&Connections(broker).Connections.Count==4,"repeated clear under same or new request ID never deletes later records");
                            Check(stateBeforeClear.SequenceEqual(RoutingStore.Bytes(store.Read()))&&host.RelayGateOpen,"connection queries/clears change no saved/active/engine state or sockets");
                            var unavailable=new RoutingBroker(Owner,store,runtime,true);
                            Check(Connections(unavailable).Availability==DailyConnectionAvailability.Unavailable&&Connections(unavailable).Connections.Count==0,"SCM-style broker without in-process source truthfully returns Unavailable");
                        }
                        // Keep every client socket open until the ordinary original shutdown finishes.
                        await broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        Check(new RoutingStore(path,Owner).Read().State==ExperimentalRunState.Stopped&&worker.ConfirmedNormalExit&&worker.Native.StopRevision==2&&lifecycle.Unloads==1,"second-generation Stop travels original reader/pump/exit and persists stopped after controlled unload proof");
                    }
                    else
                    {
                        Check(state.State==ExperimentalRunState.Unknown&&state.ApplyPhase==DailyApplyPhase.Unknown&&state.SavedRevision==2&&state.ActivePublicationId is null&&!runtime.NativeGateVerified,"lost Activate reply stays Unknown with saved draft and no invented active identity");
                        await Roundtrip(oldA,31,token);await Roundtrip(otherC,32,token);
                        Check(!host.RelayGateOpen&&!host.Completion.IsCompleted&&!worker.Native.Disposed&&host.TrackedSocketCount==5,"publication Unknown pauses admission while old A/C tunnels continue to exchange bytes");
                        Check(RoutingStore.Bytes(receipt).SequenceEqual(RoutingStore.Bytes(broker.Handle(request,Owner)))&&worker.Sends==1&&worker.Native.Activations==2,"uncertain Apply replay never redispatches private publish or native activation");
                        await broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        Check(new RoutingStore(path,Owner).Read().State==ExperimentalRunState.Unknown&&!worker.ConfirmedNormalExit&&worker.Native.StopRevision==0&&lifecycle.Unloads==0,"unknown original activation cannot manufacture Stop confirmation or owned unload");
                    }
                    await Task.WhenAll(servers).WaitAsync(TimeSpan.FromSeconds(3));Check(host.OpenSocketCount==0&&worker.Core.IsCompleted,"original shutdown closes all owned loopback sockets and waits original worker core");
                }
                finally
                {
                    if(worker is not null){worker.Input.End();worker.Host.RequestStop();try{await worker.Core.WaitAsync(TimeSpan.FromSeconds(3));await worker.Completion.WaitAsync(TimeSpan.FromSeconds(3));}catch{}worker.ReleaseMemory();}
                    deadline.Cancel();foreach(var task in servers)try{await task;}catch(OperationCanceledException){}
                }
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} APPLY INTEGRATION CHECKS PASSED; actual v3 broker/runtime/store and worker reader/router/pump/host/connectors, memory pipes and fake process/SCM/native/redirect metadata; TCP loopback only.");
    }
    private static async Task WaitCapture(RoutingBroker broker,int count)
    {using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(4));while(true){var snapshot=Connections(broker);if(snapshot.Availability==DailyConnectionAvailability.Available&&snapshot.Connections.Count>=count)return;await Task.Delay(20,deadline.Token);}}
    private static DailyConnectionsResult Connections(RoutingBroker broker,Guid? rule=null,Guid? upstream=null,int limit=100)
    {var response=broker.Handle(Request("get_connections",new DailyGetConnectionsPayload(rule,upstream,limit)),Owner);if(!response.Success)throw new InvalidDataException(response.Error?.Code);return DailyRoutingProtocol.Parse<DailyConnectionsResult>(Encoding.UTF8.GetBytes(response.Payload!.Value.GetRawText()));}
    private static async Task RejectSocks(TcpListener listener,CancellationToken stop)
    {using var peer=await listener.AcceptTcpClientAsync(stop);byte[] greeting=new byte[3];await peer.GetStream().ReadExactlyAsync(greeting,stop);await peer.GetStream().WriteAsync(new byte[]{5,255},stop);}
    private static DailyUpstream Upstream(string name,TcpListener listener,ExperimentalProxyKind kind)=>new(){Id=Guid.NewGuid(),Name=name,Kind=kind,Ipv4="127.0.0.1",Port=((IPEndPoint)listener.LocalEndpoint).Port};
    internal static DriverApplicationId Resolve(string path)=>DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes((path.EndsWith("a.exe",StringComparison.OrdinalIgnoreCase)?@"\device\harddiskvolume3\a.exe":@"\device\harddiskvolume3\c.exe")+'\0'));
    internal static byte[] Request(string op,object payload)=>RoutingStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=Guid.NewGuid(),Operation=op,Payload=JsonSerializer.SerializeToElement(payload,RoutingStore.Json)});
    private static byte[] Apply(DailyRoutingState before,DailyConfiguration config,Guid? expected=null)=>Request("apply",new DailyApplyPayload{RunId=before.RunId!.Value,ExpectedSavedRevision=before.SavedRevision,ExpectedActiveSavedRevision=before.ActiveSavedRevision!.Value,ExpectedPublicationId=expected??before.ActivePublicationId!.Value,Configuration=config});
    private static DailyRoutingState Read(RoutingBroker broker)=>RoutingStore.Parse<DailyRoutingState>(Encoding.UTF8.GetBytes(broker.Handle(Request("get_state",new{}),Owner).Payload!.Value.GetRawText()));
    private static async Task<TcpClient> Connect(Worker worker,uint ordinal,CancellationToken stop)
    {var client=new TcpClient();client.Client.Bind(new IPEndPoint(IPAddress.Loopback,0));worker.Ordinals[((IPEndPoint)client.Client.LocalEndPoint!).Port]=ordinal;await client.ConnectAsync(worker.Host.ListenerEndpoint!,stop);return client;}
    private static async Task<byte> Marker(TcpClient client,CancellationToken stop){byte[] one=new byte[1];await client.GetStream().ReadExactlyAsync(one,stop);return one[0];}
    private static async Task Roundtrip(TcpClient client,byte value,CancellationToken stop){await client.GetStream().WriteAsync(new[]{value},stop);if(await Marker(client,stop)!=value)throw new InvalidDataException("Wrong loopback echo.");}
    // Only the process, SYSTEM/SCM identity and standard-pipe surfaces are substitutes here.
    internal sealed class Worker:IBrokerWorker,IDailyPublicationWorker
    {
        internal readonly DailyWorkerChannelChecks.Pipe Input=new(),Output=new();internal readonly DailyWorkerChannelChecks.Native Native=new();internal readonly ConcurrentDictionary<int,uint> Ordinals=new();
        internal Func<BrokerWorkerObservation,BrokerWorkerObservation>? Mutate;
        internal readonly ExperimentalIpv4Host Host;internal readonly Task<int> Core;internal int Sends,Opens,Authorizations;
        private readonly Guid run;private readonly CancellationTokenSource stop=new();private readonly SemaphoreSlim write=new(1,1);private readonly DailyWorkerReplyRouter replies;private readonly TaskCompletionSource first=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ExperimentalHostProcessIdentity OriginalIdentity=>new(77,88);public Task FirstObservation=>first.Task;public Task Completion{get;}public bool ConfirmedNormalExit{get;private set;}
        internal Worker(DailyPrivateRun start,RoutingStore store,Action<BrokerWorkerObservation> observe,RecentConnections? recent=null,bool remote=false,uint mask=7)
        {
            Native.Mask=mask;run=start.RunId;replies=new(run);ExperimentalIpv4Host? host=null;
            host=new(new DailyHostStart(start.RunId,start.InstanceId,start.SavedRevision,start.Configuration,Owner,store,Resolve,recent,remote?new(start.RunId,start.InstanceId):null),()=>{Opens++;return Native;},new DailyWorkerChannelChecks.Redirect(()=>host!.RoutePublication!,socket=>Ordinals[((IPEndPoint)socket.RemoteEndPoint!).Port]),()=>OriginalIdentity);Host=host;
            Core=RunCore();Completion=Monitor(observe);
        }
        private async Task<int> RunCore(){await RoutingWorker.ReadStartAuthorizationAsync(Input,run,CancellationToken.None);return await RoutingWorker.RunHostAsync(Host,run,Input,Output,stop,new WorkerStartupDiagnostic(),true);}
        private async Task Monitor(Action<BrokerWorkerObservation> observe)
        {ConfirmedNormalExit=await WorkerObservationPump.RunAsync(run,()=>replies.ReadObservationAsync(Output),message=>observe(Mutate?.Invoke(message)??message),()=>{replies.Close();Input.End();},async()=>await Core,()=>first.TrySetResult(),true,true);}
        public async Task AuthorizeStartAsync(Guid id,CancellationToken token){if(id!=run)throw new InvalidDataException();await write.WaitAsync(token);try{Authorizations++;await BrokerPrivateFrames.WriteAsync(Input,new WorkerCommand("start",id,null,null));}finally{write.Release();}}
        public async Task<DailyPublishReply> SendPublicationAsync(byte[] body,TimeSpan limit)
        {
            Task<DailyPublishReply> original;await write.WaitAsync();try{original=replies.Register(body,out bool fresh);if(fresh){Sends++;await BrokerPrivateFrames.WriteBodyAsync(Input,body);}}finally{write.Release();}
            try{return await original.WaitAsync(limit);}catch(TimeoutException){return DailyWorkerPublication.Reply(DailyWorkerPublication.ParseCommand(body),"Pending");}
        }
        public async Task SendStopAsync(Guid id){if(id!=run)throw new InvalidDataException();await write.WaitAsync();try{if(!Core.IsCompleted)await BrokerPrivateFrames.WriteAsync(Input,new WorkerCommand("stop",id,null,null));}finally{write.Release();}}
        public async ValueTask DisposeAsync(){await Completion;}
        internal void ReleaseMemory(){stop.Dispose();write.Dispose();}
    }
    internal sealed class Lifecycle:IBrokerRuntime
    {internal int Unloads;public Task<bool> HasUnknownExistingObjectsAsync()=>Task.FromResult(false);public Task LoadFreshDriverAsync()=>Task.CompletedTask;public Task UnloadOwnedDriverAsync(){Unloads++;return Task.CompletedTask;}public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart s,Action<BrokerWorkerObservation> o,CancellationToken c)=>throw new NotSupportedException();}
}
