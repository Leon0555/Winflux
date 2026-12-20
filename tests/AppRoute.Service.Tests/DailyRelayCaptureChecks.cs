using System.Reflection;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyRelayCaptureChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        var run=Guid.NewGuid();var instance=Guid.NewGuid();var token=Guid.NewGuid();
        var context=new DailyRedirectContext(token,1,0,new(1,999,new(System.Net.IPAddress.Parse("203.0.113.7"),443)));
        var source=new DailyRelayCapture(run,instance);
        for(int i=0;i<6;i++)source.Record(run,instance,context,true);
        var first=RoutingStore.Parse<DailyRelayBatch>(Encoding.UTF8.GetBytes(source.Encode().GetRawText()));var second=RoutingStore.Parse<DailyRelayBatch>(Encoding.UTF8.GetBytes(source.Encode().GetRawText()));
        Check(first.Sequence==1&&first.Items.Length==4&&second.Sequence==2&&second.Items.Length==2&&first.Available&&second.Available,"source drains only a small ordered batch per original heartbeat");
        Check(RoutingStore.Bytes(first).Length<=DailyRelayCapture.MaximumBytes,"private batch fits fixed byte bound");
        Check(RoutingStore.Parse<DailyRelayBatch>(Encoding.UTF8.GetBytes(source.Encode(true).GetRawText())).Available,"drained terminal sends only final availability summary");
        var full=new DailyRelayCapture(run,instance);for(int i=0;i<65;i++)full.Record(run,instance,context,true);var dropped=RoutingStore.Parse<DailyRelayBatch>(Encoding.UTF8.GetBytes(full.Encode().GetRawText()));Check(!dropped.Available&&dropped.Items.Length==0,"queue full never waits and never claims successful collection");
        var ending=new DailyRelayCapture(run,instance);ending.Record(run,instance,context,true);var summary=RoutingStore.Parse<DailyRelayBatch>(Encoding.UTF8.GetBytes(ending.Encode(true).GetRawText()));Check(!summary.Available&&summary.Items.Length==0,"Stop does not flush records or wait on a backlog");
        var busy=new DailyRelayCapture(run,instance);var gate=typeof(DailyRelayCapture).GetField("sync",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(busy)!;var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder=Task.Run(()=>{lock(gate){entered.SetResult();release.Task.GetAwaiter().GetResult();}});await entered.Task;var watch=System.Diagnostics.Stopwatch.StartNew();busy.Record(run,instance,context,true);var busyBatch=busy.Encode(true);watch.Stop();release.SetResult();await holder;Check(watch.Elapsed<TimeSpan.FromSeconds(1)&&!RoutingStore.Parse<DailyRelayBatch>(Encoding.UTF8.GetBytes(busyBatch.GetRawText())).Available,"source record and terminal summary never wait on capture contention");
        var control=new BrokerWorkerObservation("ready",run,1,true,false,false,false,null,new(instance,token,1,12345));
        var old=BrokerPrivateFrames.ParseObservation(RoutingStore.Bytes(control));Check(old==control&&old.Capture is null,"old observation frame remains readable without capture field");
        foreach(string capture in new[]{"123","{\"bad\":true}","{\"x\":1,\"x\":2}","\""+new string('x',3000)+"\""})
        {
            string json=Encoding.UTF8.GetString(RoutingStore.Bytes(control));json=json[..^1]+",\"capture\":"+capture+"}";
            var parsed=BrokerPrivateFrames.ParseObservation(Encoding.UTF8.GetBytes(json));ManagedBrokerWorker.ValidateObservation(parsed,run);Check(parsed with{Capture=null}==control,"capture type/size/duplicate-data fault does not corrupt valid readiness frame");
        }
        string duplicate=Encoding.UTF8.GetString(RoutingStore.Bytes(control));duplicate=duplicate[..^1]+",\"capture\":{},\"capture\":{}}";Check(BrokerPrivateFrames.ParseObservation(Encoding.UTF8.GetBytes(duplicate)).Capture!.Value.ValueKind==JsonValueKind.Null,"duplicate capture field is isolated as unavailable data");
        var fixtureUpstream=new DailyUpstream{Id=Guid.NewGuid(),Name="map",Kind=ExperimentalProxyKind.Socks5,Ipv4="127.0.0.1",Port=1080};
        var fixtureConfig=new DailyConfiguration{SchemaVersion=3,Upstreams=[fixtureUpstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=fixtureUpstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
        JsonElement Packet(long number)=>JsonSerializer.SerializeToElement(new DailyRelayBatch("Winflux.Daily.RelayBatch.v1",run,instance,number,true,[]),RoutingStore.Json);
        var collection=new RecentConnections();collection.BeginRemote();var receiver=new DailyRelayReceiver(run,instance,fixtureConfig,collection);var peer=new Peer();receiver.Receive(control with{Capture=Packet(1)},peer);
        Check(collection.Read(new(null,null,1)).Availability==DailyConnectionAvailability.Available,"first verified source batch establishes collection availability");
        typeof(RecentConnections).GetField("validUntil",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(collection,DateTimeOffset.UtcNow.AddSeconds(-1));Check(collection.Read(new(null,null,1)).Availability==DailyConnectionAvailability.Unavailable,"stalled heartbeat lease cannot claim collection is current");
        receiver.Receive(control with{Capture=Packet(2)},peer);Check(collection.Read(new(null,null,1)).Availability==DailyConnectionAvailability.Available,"ordered healthy batch can renew observation lease without losing data");
        receiver.Receive(control with{Capture=Packet(3)},new Peer());Check(collection.Read(new(null,null,1)).Availability==DailyConnectionAvailability.Unavailable,"same numeric identity on another worker object cannot replace held original source");
        const string owner="S-1-5-21-101-202-303-1001";string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"capture-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            foreach(string fault in new[]{"old","order","identity","oversize","token","ordinal","field","gap","duplicate","run","availability","count","terminal"})
            {
                string folder=Path.Combine(root,fault);Directory.CreateDirectory(folder);var store=RoutingStore.CreateOffline(Path.Combine(folder,"experiment.db"),owner);var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="fixture",Kind=ExperimentalProxyKind.Socks5,Ipv4="127.0.0.1",Port=1080};
                var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};store.WriteState(store.Read() with{SavedRevision=1,SavedConfiguration=config});
                var recent=new RecentConnections();DailyApplyIntegrationChecks.Worker? worker=null;var lifecycle=new DailyApplyIntegrationChecks.Lifecycle();
                var runtime=new WorkerRoutingRuntime(lifecycle,(start,observe,_)=>
                {
                    worker=new(start,store,observe,remote:true);worker.Mutate=message=>
                    {
                        if(fault=="terminal"&&message.Kind=="terminal")return message with{Capture=JsonSerializer.SerializeToElement(123)};
                        if(message.Kind!="ready"||fault=="terminal")return message;
                        if(fault=="old")return message with{Capture=null};
                        var batch=RoutingStore.Parse<DailyRelayBatch>(Encoding.UTF8.GetBytes(message.Capture!.Value.GetRawText()));
                        if(fault is "gap" or "duplicate" && batch.Sequence!=2)return message;
                        var wrong=fault switch
                        {
                            "order"=>JsonSerializer.SerializeToElement(batch with{Sequence=batch.Sequence+1},RoutingStore.Json),
                            "gap"=>JsonSerializer.SerializeToElement(batch with{Sequence=3},RoutingStore.Json),
                            "duplicate"=>JsonSerializer.SerializeToElement(batch with{Sequence=1},RoutingStore.Json),
                            "run"=>JsonSerializer.SerializeToElement(batch with{RunId=Guid.NewGuid()},RoutingStore.Json),
                            "availability"=>JsonSerializer.SerializeToElement(batch with{Available=false},RoutingStore.Json),
                            "count"=>JsonSerializer.SerializeToElement(batch with{Items=Enumerable.Repeat(new DailyRelayItem(message.Daily!.PublicationId,1,0,true,DateTimeOffset.UtcNow),5).ToArray()},RoutingStore.Json),
                            "identity"=>JsonSerializer.SerializeToElement(batch with{InstanceId=Guid.NewGuid()},RoutingStore.Json),
                            "oversize"=>JsonSerializer.SerializeToElement(new string('x',3000)),
                            "token"=>JsonSerializer.SerializeToElement(batch with{Items=[new(Guid.NewGuid(),1,0,true,DateTimeOffset.UtcNow)]},RoutingStore.Json),
                            "ordinal"=>JsonSerializer.SerializeToElement(batch with{Items=[new(message.Daily!.PublicationId,1,99,true,DateTimeOffset.UtcNow)]},RoutingStore.Json),
                            _=>JsonSerializer.SerializeToElement(new{schema="bad"})
                        };
                        return message with{Capture=wrong};
                    };return Task.FromResult<IBrokerWorker>(worker);
                },store.VerifyReady,()=>{},()=>new(50,100),store.VerifyTerminal,publications:new(store,owner,DailyApplyIntegrationChecks.Resolve),recent:recent);
                var broker=new RoutingBroker(owner,store,new DailyExpectedPublicationChecks.ControlledAdapter(runtime),recent:recent);
                try
                {
                    var startReply=broker.Handle(DailyApplyIntegrationChecks.Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),owner);await broker.Pending.WaitAsync(TimeSpan.FromSeconds(4));
                    Check(startReply.Success&&store.Read().State==ExperimentalRunState.Running&&runtime.NativeGateVerified,"old/malformed capture leaves actual runtime readiness healthy");
                    if(fault is "gap" or "duplicate")await Task.Delay(2200);
                    var response=broker.Handle(DailyApplyIntegrationChecks.Request("get_connections",new DailyGetConnectionsPayload(null,null,100)),owner);var result=DailyRoutingProtocol.Parse<DailyConnectionsResult>(Encoding.UTF8.GetBytes(response.Payload!.Value.GetRawText()));
                    Check(result.Availability==(fault=="terminal"?DailyConnectionAvailability.Available:DailyConnectionAvailability.Unavailable)&&result.Connections.Count==0&&runtime.NativeGateVerified,"wrong order/run/token/ordinal or malformed batch never reports available");
                    if(fault=="availability")
                    {
                        var before=store.Read();var edited=config with{Upstreams=[upstream with{Name="new saved name"}]};
                        var apply=broker.Handle(DailyApplyIntegrationChecks.Request("apply",new DailyApplyPayload{RunId=before.RunId!.Value,ExpectedSavedRevision=before.SavedRevision,ExpectedActiveSavedRevision=before.ActiveSavedRevision!.Value,ExpectedPublicationId=before.ActivePublicationId!.Value,Configuration=edited}),owner);
                        Check(apply.Success,"unavailable collection does not refuse original coordinated Apply");await broker.Pending.WaitAsync(TimeSpan.FromSeconds(4));
                        Check(store.Read().ApplyPhase==DailyApplyPhase.Confirmed&&store.Read().NativeRevision==2&&runtime.NativeGateVerified&&recent.Read(new(null,null,1)).Availability==DailyConnectionAvailability.Unavailable,"Apply confirms exact second generation while capture failure stays isolated");
                    }
                    await broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(4));Check(store.Read().State==ExperimentalRunState.Stopped&&worker!.ConfirmedNormalExit,"capture failure cannot change original terminal/Stop/exit proof");
                    if(fault=="terminal")Check(recent.Read(new(null,null,1)).Availability==DailyConnectionAvailability.Unavailable,"bad terminal capture cannot invalidate terminal proof but invalidates collection");
                }
                finally{if(worker is not null){worker.Input.End();worker.Host.RequestStop();try{await worker.Core.WaitAsync(TimeSpan.FromSeconds(3));await worker.Completion;}catch{}worker.ReleaseMemory();}}
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} RELAY CAPTURE CHECKS PASSED; production codec/runtime and substituted process/native boundaries; no SYSTEM/SCM/device/WFP/external network.");
        await DailyApplyIntegrationChecks.RunAsync(remote:true);
    }
    private sealed class Peer:IBrokerWorker,IDailyPublicationWorker
    {
        private readonly TaskCompletionSource exit=new();public ExperimentalHostProcessIdentity OriginalIdentity=>new(77,88);public Task Completion=>exit.Task;public Task FirstObservation=>Task.CompletedTask;public bool ConfirmedNormalExit=>false;
        public Task AuthorizeStartAsync(Guid run,CancellationToken token)=>throw new NotSupportedException();public Task SendStopAsync(Guid run)=>throw new NotSupportedException();public Task<DailyPublishReply> SendPublicationAsync(byte[] body,TimeSpan limit)=>throw new NotSupportedException();public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
}
