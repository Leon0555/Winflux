using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyRuntimeLinkChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;
        void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool rejected=false;try{action();}catch(Exception e)when(e is ArgumentException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or JsonException){rejected=true;}Check(rejected,name);}
        const string owner="S-1-5-21-101-202-303-1001";
        using var upstreamA=new TcpListener(IPAddress.Loopback,0);using var upstreamB=new TcpListener(IPAddress.Loopback,0);upstreamA.Start();upstreamB.Start();
        var config=new DailyConfiguration{SchemaVersion=3,Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true},Upstreams=[new(){Id=Guid.NewGuid(),Name="A",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="127.0.0.1",Port=1080}],Rules=[]};
        config=config with{Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=config.Upstreams[0].Id}]};
        var secondUpstream=new DailyUpstream{Id=Guid.NewGuid(),Name="B",Kind=ExperimentalProxyKind.Socks5,Ipv4="127.0.0.1",Port=((IPEndPoint)upstreamB.LocalEndpoint).Port};
        config=config with{Upstreams=[config.Upstreams[0] with{Port=((IPEndPoint)upstreamA.LocalEndpoint).Port},secondUpstream],Rules=[config.Rules[0],new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\b.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=secondUpstream.Id}]};
        var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
        byte[] Request(string op,object payload,Guid? id=null)=>RoutingStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=id??Guid.NewGuid(),Operation=op,Payload=JsonSerializer.SerializeToElement(payload,RoutingStore.Json)});
        byte[] dailyQuery=DailyDriverWire.Encode(new(DriverCommand.Query,1)),oldQuery=ExperimentalDriverWire.Encode(new(DriverCommand.Query,1));
        Check(WindowsExperimentalDriverDevice.ValidatePairing(dailyQuery,true)==104&&WindowsExperimentalDriverDevice.ValidatePairing(oldQuery,false)==72,"explicit native ABI selects exact reply sizes");
        Reject(()=>WindowsExperimentalDriverDevice.ValidatePairing(oldQuery,true),"daily transport rejects 1.1 before any IOCTL");
        Reject(()=>WindowsExperimentalDriverDevice.ValidatePairing(dailyQuery,false),"legacy transport rejects 1.2 before any IOCTL");
        Reject(()=>WindowsExperimentalDriverDevice.ValidatePairing(dailyQuery[..47],true),"truncated transport header rejected");
        Guid pumpRun=Guid.NewGuid();int count=0;bool inputClosed=false;
        var readyMessage=new BrokerWorkerObservation("ready",pumpRun,1,true,false,false,false,null,new(Guid.NewGuid(),Guid.NewGuid(),1,12345));
        var messages=new Queue<BrokerWorkerObservation>(Enumerable.Repeat(readyMessage,10));messages.Enqueue(readyMessage with{Kind="terminal",GateOpen=false,NormalStopConfirmed=true,SocketsClosed=true});
        bool normalPump=await WorkerObservationPump.RunAsync(pumpRun,()=>Task.FromResult(messages.Dequeue()),_=>count++,()=>inputClosed=true,()=>Task.FromResult(0),()=>{},true,true);
        Check(normalPump&&inputClosed&&count==11,"continuous v3 private pump accepts repeated readiness and still waits for terminal plus exact zero exit");
        using(var frame=new MemoryStream())
        {
            await BrokerPrivateFrames.WriteAsync(frame,readyMessage);frame.Position=0;
            Check((await BrokerPrivateFrames.ReadAsync<BrokerWorkerObservation>(frame)).Daily==readyMessage.Daily,"existing strict framed private channel roundtrips daily identity evidence");
        }
        string root=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch","daily-runtime-"+Guid.NewGuid()));Directory.CreateDirectory(root);
        try
        {
            string path=Path.Combine(root,"experiment.db");var store=RoutingStore.CreateOffline(path,owner);store.WriteState(store.Read() with{SavedRevision=1,SavedConfiguration=config});
            var lifecycle=new FakeLifecycle();FakeWorker? worker=null;Native? native=null;bool rejectActivation=false;var ordinals=new System.Collections.Concurrent.ConcurrentDictionary<int,uint>();
            var runtime=new WorkerRoutingRuntime(lifecycle,(start,observe,_)=>
            {
                native=new Native{RejectActivation=rejectActivation};ExperimentalIpv4Host? host=null;host=new ExperimentalIpv4Host(new DailyHostStart(start.RunId,start.InstanceId,start.SavedRevision,start.Configuration,owner,store,_=>app),()=>native,new RedirectIo(()=>host!.RoutePublication!,ordinals));
                worker=new FakeWorker(start,host,observe);return Task.FromResult<IBrokerWorker>(worker);
            },store.VerifyReady,()=>Check(lifecycle.Unloads==1&&worker!.ConfirmedNormalExit&&native!.Disposed,"independent cleanup boundary follows exact worker exit and device disposal"),()=>new(50,100));
            var broker=new RoutingBroker(owner,store,runtime);
            byte[] start=Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null});
            var accepted=broker.Handle(start,owner);Check(accepted.Success,"protected v3 start accepted with saved revision");
            Check(RoutingStore.Bytes(broker.Handle(start,owner)).SequenceEqual(RoutingStore.Bytes(accepted)),"same start request returns original receipt");
            await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));var running=store.Read();
            Check(running.State==ExperimentalRunState.Running&&running.NativeRevision==1&&running.ActiveSavedRevision==1&&running.ActivePublicationId!=Guid.Empty,"fake worker links same run saved/native/publication identity");
            Check(lifecycle.Loads==1&&native!.Commands.Count(c=>c==DriverCommand.Stage)==1,"duplicate start does not reload or publish twice");
            Check(worker!.Host.RelayGateOpen&&worker.Host.RoutePublication!.Token==running.ActivePublicationId,"gate opened after frozen mapping and actual readback");
            var proof=new DailyRuntimeIdentity(running.RunId!.Value,worker.Host.RoutePublication!.InstanceId,running.ActivePublicationId!.Value,1,1,worker.Host.ListenerEndpoint!.Port);
            Reject(()=>store.VerifyReady(proof with{InstanceId=Guid.NewGuid()}),"journal refuses different worker instance");
            Reject(()=>store.VerifyReady(proof with{PublicationId=Guid.NewGuid()}),"journal refuses unknown publication");
            Reject(()=>store.VerifyReady(proof with{ListenerPort=proof.ListenerPort==65535?1:proof.ListenerPort+1}),"journal refuses different listener than dispatched Stage");
            Reject(()=>QuiescenceRuntimeReader.Read(root,owner,(_,_)=>{},daily:true),"v3 quiescence cannot turn Running into stopped");
            Check(WindowsExperimentalDriverDevice.ValidatePairing(worker.Host.RoutePublication!.StageBytes,true)==104,"full native Stage is paired at 33192/104");
            Check(!broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),owner).Success,"concurrent new start refused");
            Check(broker.Handle(Request("save",new DailySavePayload(1,config)),owner).Error?.Code=="run_conflict","save cannot race live runtime");
            var apply=new DailyApplyPayload{RunId=running.RunId!.Value,ExpectedSavedRevision=1,ExpectedActiveSavedRevision=1,ExpectedPublicationId=running.ActivePublicationId!.Value,Configuration=config};
            Check(broker.Handle(Request("apply",apply),owner).Error?.Code=="online_apply_unvalidated"&&store.Read().SavedRevision==1,"real adapter online Apply remains gated before saved/native mutation");
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(6));
            Task aServer=ProxyServer(upstreamA,false,(byte)'A',deadline.Token),bServer=ProxyServer(upstreamB,true,(byte)'B',deadline.Token);
            using var clientA=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);using var clientB=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
            foreach(var pair in new[]{(Client:clientA,Ordinal:0u),(Client:clientB,Ordinal:1u)})
            {
                pair.Client.Bind(new IPEndPoint(IPAddress.Loopback,0));ordinals[((IPEndPoint)pair.Client.LocalEndPoint!).Port]=pair.Ordinal;
                await pair.Client.ConnectAsync(worker.Host.ListenerEndpoint!,deadline.Token);
            }
            using var streamA=new NetworkStream(clientA,false);using var streamB=new NetworkStream(clientB,false);byte[] marks=new byte[2];await streamA.ReadExactlyAsync(marks.AsMemory(0,1),deadline.Token);await streamB.ReadExactlyAsync(marks.AsMemory(1,1),deadline.Token);
            Check(marks.SequenceEqual(new byte[]{(byte)'A',(byte)'B'}),"same live host routes frozen ordinals to distinct HTTP/SOCKS loopback upstreams");
            Check(worker.Host.TrackedSocketCount==5,"original registry owns listener and both accepted/outbound socket pairs");
            Check(!broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=Guid.NewGuid()}),owner).Success,"wrong run cannot stop worker");
            byte[] stop=Request("stop",new ExperimentalStopPayload{RunId=running.RunId});Check(broker.Handle(stop,owner).Success,"same run stop accepted");
            await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(aServer,bServer).WaitAsync(deadline.Token);
            Check(store.Read().State==ExperimentalRunState.Stopped&&!worker.Host.RelayGateOpen&&worker.Host.OpenSocketCount==0,"Stopped follows native Stop readback socket reclamation worker completion and unload");
            Check(native!.Commands.Contains(DriverCommand.Stop)&&lifecycle.Unloads==1,"one native stop and one original owned unload");
            Check(broker.Handle(stop,owner).Success&&lifecycle.Unloads==1,"stop replay cannot repeat cleanup");
            Check(QuiescenceRuntimeReader.Read(root,owner,(_,_)=>{},daily:true).PersistedState=="Stopped","explicit v3 quiescence reads closed stopped schema3");
            Reject(()=>QuiescenceRuntimeReader.Read(root,owner,(_,_)=>{}),"v2 quiescence still refuses schema3");
            Reject(()=>QuiescenceRuntimeReader.Read(root,"S-1-5-21-9-9-9-1001",(_,_)=>{},daily:true),"v3 quiescence verifies original owner");
            string foreign=Path.Combine(root,"run-foreign.json");File.WriteAllText(foreign,"unconfirmed");Reject(()=>QuiescenceRuntimeReader.Read(root,owner,(_,_)=>{},daily:true),"v3 quiescence refuses retained intent or sidecar");File.Delete(foreign);
            foreach(var mode in new[]{ExperimentalQuiescence.DailyMode,ExperimentalQuiescence.DailyDisabledMode,ExperimentalQuiescence.DailyRetiredMode})
            {
                using var output=new StringWriter();using var error=new StringWriter();Guid nonce=Guid.NewGuid();
                int exit=await ExperimentalQuiescence.RunDailyAsync([mode,nonce.ToString("D")],new QuiescenceFake(root,owner,mode==ExperimentalQuiescence.DailyRetiredMode),output,error);
                Check(exit==0&&ExperimentalQuiescence.ParseDailyReceipt(Encoding.UTF8.GetBytes(output.ToString()),mode==ExperimentalQuiescence.DailyDisabledMode,mode==ExperimentalQuiescence.DailyRetiredMode).RequestId==nonce,"explicit v3 demand/disabled/retired receipt reuses original absence proof and binds nonce");
                Reject(()=>ExperimentalQuiescence.ParseReceipt(Encoding.UTF8.GetBytes(output.ToString())),"v3 receipt cannot be interpreted by legacy v2 parser");
            }

            // Fresh run reloads the native instance, rather than resetting a retained instance.
            lifecycle.Unloads=0;
            Check(broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=1}),owner).Success,"explicit second run accepts timed mode");
            await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));Guid second=store.Read().RunId!.Value;
            Check(second!=running.RunId&&lifecycle.Loads==2,"second run gets new identity and fresh driver load");
            await runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5));await Wait(()=>store.Read().State==ExperimentalRunState.Stopped);
            Check(store.Read().State==ExperimentalRunState.Stopped,"timed mode automatically observes complete normal cleanup");

            lifecycle.Unloads=0;
            Check(broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),owner).Success,"retained-stop fixture starts same explicit v3 lifecycle");await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            using(var stopGate=new ManualResetEventSlim())
            {
                native!.StopGate=stopGate;
                Check(broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=store.Read().RunId}),owner).Success,"Stop accepted before original fake native Stop completes");
                await native.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!broker.Pending.IsCompleted&&store.Read().State==ExperimentalRunState.Unknown&&!worker!.Host.RelayGateOpen&&worker.Host.OpenSocketCount==0,"pending original Stop retains task/context while closing gate and sockets");
                stopGate.Set();await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
                Check(store.Read().State==ExperimentalRunState.Stopped,"only original Stop return readback and exact cleanup permit Stopped");
            }

            // A native identity change is observed by the same periodic host query, closing gate.
            lifecycle.Unloads=0;
            Check(broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),owner).Success,"continuous mode starts without duration");await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            native!.WrongToken=true;
            await Wait(()=>!worker!.Host.RelayGateOpen);
            await Wait(()=>runtime.Completion.IsCompleted);
            Check(!runtime.NativeGateVerified&&store.Read().State!=ExperimentalRunState.Running,"lost native token never leaves healthy Running readback");
            Check(worker!.Host.OpenSocketCount==0&&lifecycle.Unloads==0,"identity-loss path closes sockets without guessing native unload ownership outcome");
            Check(broker.Handle(Request("get_state",new{}),owner).Payload!.Value.GetProperty("activePublicationId").ValueKind==JsonValueKind.Null,"lost identity clears exposed active publication");
            Check(!broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),owner).Success,"Unknown is not adopted as a replacement run");
            Guid failedRun=store.Read().RunId!.Value;
            var cleanupGate=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lifecycle.Recover=_=>cleanupGate.Task;
            byte[] recoveryStop=Request("stop",new ExperimentalStopPayload{RunId=failedRun});
            Check(broker.Handle(recoveryStop,owner).Success,"explicit Stop accepts recovery after the worker has failed");
            await Wait(()=>lifecycle.Recoveries==1);
            Check(lifecycle.RecoveredRun is {BrokerProcessId:50,BrokerCreationFileTime:100} original&&original.RunId==failedRun,"manual Stop recovers only the original run of the original broker");
            Check(!broker.Pending.IsCompleted&&store.Read().State==ExperimentalRunState.Unknown,"unproven cleanup stays Unknown while the one task is pending");
            Check(broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=failedRun}),owner).Success&&!broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),owner).Success,"duplicate Stop cannot dispatch a second recovery or race a fresh Start");
            cleanupGate.SetResult(true);
            await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            Check(store.Read() is {State:ExperimentalRunState.Stopped,ReasonCode:"daily_stopped",SavedRevision:1}&&RoutingStore.Bytes(store.Read().SavedConfiguration).SequenceEqual(RoutingStore.Bytes(config))&&worker!.Disposed&&lifecycle.Recoveries==1,"verified recovery publishes Stopped and retains the saved configuration");

            rejectActivation=true;
            lifecycle.Recover=_=>Task.FromResult(true);
            Check(broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),owner).Success,"start before the first native publication can fail after the original worker launches");
            await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            await runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Check(store.Read().State==ExperimentalRunState.Unknown&&!runtime.NativeGateVerified&&lifecycle.Recoveries==1,"worker exit before readiness does not claim a run or trigger automatic recovery");
            broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=store.Read().RunId}),owner);
            await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            Check(store.Read().State==ExperimentalRunState.Stopped&&lifecycle.Recoveries==2,"manual Stop recovers the same owned worker even before its first publication readback");
            rejectActivation=false;

            Check(broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),owner).Success,"user can start again after recovered Stop");
            await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            Check(store.Read() is {State:ExperimentalRunState.Running} restarted&&restarted.RunId!=failedRun,"restart after recovery opens a fresh run");
            lifecycle.Recover=_=>Task.FromResult(false);
            native!.RejectStop=true;
            Check(broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=store.Read().RunId}),owner).Success,"manual Stop accepts a run whose native Stop will fail");
            await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            Check(store.Read() is {State:ExperimentalRunState.Unknown,ReasonCode:"daily_stop_unverified"}&&lifecycle.Recoveries==3&&!worker!.Disposed,"missing cleanup proof leaves the failed run Unknown");
            broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=store.Read().RunId}),owner);
            await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            Check(lifecycle.Recoveries==3,"failed owned cleanup is never dispatched a second time");

            var initialLifecycle=new FakeLifecycle{UnknownExisting=true};var initialRuntime=new WorkerRoutingRuntime(initialLifecycle,(_,_,_)=>throw new Exception("must not launch"),_=>{},()=>{});
            store.WriteState(store.Read() with{State=ExperimentalRunState.Stopped});var initialBroker=new RoutingBroker(owner,store,initialRuntime);
            await initialBroker.InitializeAsync();
            Check(store.Read().State==ExperimentalRunState.Unknown&&initialLifecycle.Loads==0,"SCM initialization refuses persisted Stopped when existing native objects cannot be excluded");
            initialLifecycle.UnknownExisting=false;
            store.WriteState(store.Read() with{State=ExperimentalRunState.Stopped});
            var idleBroker=new RoutingBroker(owner,store,new WorkerRoutingRuntime(initialLifecycle,(_,_,_)=>throw new Exception("must not launch"),_=>{},()=>{}));
            await idleBroker.InitializeAsync();await idleBroker.ShutdownAsync();
            Check(store.Read().State==ExperimentalRunState.Stopped&&store.Read().SavedRevision==1&&initialLifecycle.Loads==0,"broker-only SCM stop re-proves absence and retains stopped configuration without inventing a run");
        }
        finally{foreach(var file in Directory.GetFiles(root))File.Delete(file);Directory.Delete(root);}
        Console.WriteLine($"ALL {passed} DAILY RUNTIME LINK CHECKS PASSED; fake native/SCM/process boundaries and real loopback listener, no SYSTEM/WFP validation.");
    }
    private static async Task Wait(Func<bool> condition){using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(6));while(!condition())await Task.Delay(20,stop.Token);}
    private sealed class FakeLifecycle:IBrokerRuntime
    {
        internal int Loads,Unloads;
        private int recoveries;
        internal int Recoveries=>Volatile.Read(ref recoveries);
        internal DailyPrivateRun? RecoveredRun;
        internal Func<DailyPrivateRun,Task<bool>>? Recover;
        internal bool UnknownExisting;
        public Task<bool> HasUnknownExistingObjectsAsync()=>Task.FromResult(UnknownExisting);
        public Task LoadFreshDriverAsync(){Loads++;return Task.CompletedTask;}
        public Task UnloadOwnedDriverAsync(){Unloads++;return Task.CompletedTask;}
        public Task<bool> CleanupAfterWorkerExitAsync(DailyPrivateRun record){RecoveredRun=record;Interlocked.Increment(ref recoveries);return Recover!(record);}
        public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart s,Action<BrokerWorkerObservation> o,CancellationToken c)=>throw new NotSupportedException();
    }
    private static async Task ProxyServer(TcpListener listener,bool socks,byte marker,CancellationToken stop)
    {
        using var peer=await listener.AcceptSocketAsync(stop);using var stream=new NetworkStream(peer,false);
        if(socks)
        {
            byte[] greeting=new byte[3];await stream.ReadExactlyAsync(greeting,stop);if(!greeting.SequenceEqual(new byte[]{5,1,0}))throw new InvalidDataException();await stream.WriteAsync(new byte[]{5,0},stop);
            byte[] request=new byte[10];await stream.ReadExactlyAsync(request,stop);if(!request.SequenceEqual(new byte[]{5,1,0,1,203,0,113,7,1,187}))throw new InvalidDataException();await stream.WriteAsync(new byte[]{5,0,0,1,127,0,0,1,0,1},stop);
        }
        else
        {
            var request=new List<byte>();while(request.Count<1024){byte[] value=new byte[1];await stream.ReadExactlyAsync(value,stop);request.Add(value[0]);if(Encoding.ASCII.GetString(request.ToArray()).EndsWith("\r\n\r\n",StringComparison.Ordinal))break;}
            if(Encoding.ASCII.GetString(request.ToArray())!="CONNECT 203.0.113.7:443 HTTP/1.1\r\nHost: 203.0.113.7:443\r\n\r\n")throw new InvalidDataException();await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(),stop);
        }
        await stream.WriteAsync(new[]{marker},stop);
        try{if(await stream.ReadAsync(new byte[1],stop)!=0)throw new InvalidDataException();}catch(IOException e)when(e.InnerException is SocketException{SocketErrorCode:SocketError.ConnectionReset}){}
    }
    private sealed class RedirectIo(Func<RoutePublication> publication,System.Collections.Concurrent.ConcurrentDictionary<int,uint> ordinals):IRedirectSocketIo
    {
        public int Query(Socket socket,int code,byte[] output)
        {
            if(code==WfpRedirectMetadata.QueryRecords){new byte[]{1,2,3}.CopyTo(output,0);return 3;}
            var p=publication();byte[] context=new byte[72];BinaryPrimitives.WriteUInt32LittleEndian(context,0x31525241);BinaryPrimitives.WriteUInt16LittleEndian(context.AsSpan(4),1);BinaryPrimitives.WriteUInt16LittleEndian(context.AsSpan(6),72);BinaryPrimitives.WriteUInt64LittleEndian(context.AsSpan(8),p.NativeRevision);BinaryPrimitives.WriteUInt64LittleEndian(context.AsSpan(16),999);BinaryPrimitives.WriteUInt16LittleEndian(context.AsSpan(24),2);BinaryPrimitives.WriteUInt16BigEndian(context.AsSpan(26),443);new byte[]{203,0,113,7}.CopyTo(context,32);DailyDriverWire.TokenBytes(p.Token).CopyTo(context,48);BinaryPrimitives.WriteUInt32LittleEndian(context.AsSpan(64),ordinals[((IPEndPoint)socket.RemoteEndPoint!).Port]);context.CopyTo(output,0);return 72;
        }
        public int Set(Socket socket,int code,byte[] input){if(code!=WfpRedirectMetadata.SetRecords||socket.Connected||!input.SequenceEqual(new byte[]{1,2,3}))throw new InvalidDataException();return 0;}
    }
    private sealed class QuiescenceFake(string runtime,string owner,bool retired):IQuiescenceProbe
    {
        public QuiescenceInstallation VerifyInstallationReadOnly(){string root=BrokerInstallation.ExpectedRoot;return new(owner,root,Path.Combine(root,"AppRoute.Service.exe"),Path.Combine(root,"driver","AppRoute.sys"),@"Global\AppRoute.Experimental.Worker."+owner,new string('A',64),new string('B',64));}
        public QuiescenceNativeEvidence ObserveNative(QuiescenceInstallation _)=>new(retired?0u:1u,retired?0u:1u,!retired,true,false,false,true,2,ExperimentalQuiescence.ProviderNotFound,ExperimentalQuiescence.SublayerNotFound,Enumerable.Repeat(ExperimentalQuiescence.CalloutNotFound,4).ToArray(),retired?1060:null,retired?1060:null);
        public QuiescenceRuntimeEvidence ObserveRuntimeReadOnly(QuiescenceInstallation _)=>QuiescenceRuntimeReader.Read(runtime,owner,(_,_)=>{},daily:true);
    }
    private sealed class FakeWorker(DailyPrivateRun start,ExperimentalIpv4Host host,Action<BrokerWorkerObservation> observe):IBrokerWorker
    {
        private readonly TaskCompletionSource first=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource finished=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ExperimentalIpv4Host Host=>host;
        public Task FirstObservation=>first.Task;public Task Completion=>finished.Task;public bool ConfirmedNormalExit{get;private set;}
        public bool ConfirmedProcessExit=>finished.Task.IsCompleted;
        internal bool Disposed { get; private set; }
        public Task AuthorizeStartAsync(Guid id,CancellationToken c){if(id!=start.RunId)throw new InvalidDataException();host.Start();_=Run();return Task.CompletedTask;}
        private async Task Run()
        {
            try
            {
                await host.Ready;var p=host.RoutePublication!;
                observe(new("ready",start.RunId,1,true,false,false,false,null,new(start.InstanceId,p.Token,start.SavedRevision,host.ListenerEndpoint!.Port)));first.TrySetResult();
                if(start.DurationSeconds is {} seconds)_=Task.Delay(TimeSpan.FromSeconds(seconds)).ContinueWith(_=>host.RequestStop());
                await host.Completion;
                ConfirmedNormalExit=host.NativeStopConfirmed&&host.NativeResourcesReleased&&host.OpenSocketCount==0;
                observe(new(ConfirmedNormalExit?"terminal":"unknown",start.RunId,1,false,ConfirmedNormalExit,true,!ConfirmedNormalExit,null,new(start.InstanceId,p.Token,start.SavedRevision,host.ListenerEndpoint!.Port)));
            }
            catch{ConfirmedNormalExit=false;try{observe(new("unknown",start.RunId,null,false,false,true,true));}catch{}}
            finally{first.TrySetResult();finished.TrySetResult();}
        }
        public Task SendStopAsync(Guid run){host.RequestStop();return Task.CompletedTask;}
        public async ValueTask DisposeAsync(){await Completion;Disposed=true;}
    }
    private sealed class Native:IExperimentalDriverTransport
    {
        private ulong revision,staged;private Guid token,candidate;private bool stopped;
        internal bool WrongToken,Disposed,RejectStop,RejectActivation;internal List<DriverCommand> Commands=[];internal ManualResetEventSlim? StopGate;internal TaskCompletionSource StopEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DriverTransportResult Exchange(byte[] request)
        {
            WindowsExperimentalDriverDevice.ValidatePairing(request,true);
            var command=(DriverCommand)BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(12));Commands.Add(command);
            if(command==DriverCommand.Stage){staged=1;candidate=DailyDriverWire.ReadToken(request.AsSpan(33176));}
            if(command==DriverCommand.Activate&&!RejectActivation){revision=staged;token=candidate;staged=0;candidate=Guid.Empty;}
            if(command==DriverCommand.Stop){StopEntered.TrySetResult();StopGate?.Wait();stopped=!RejectStop;}
            byte[] reply=new byte[104];request.AsSpan(0,48).CopyTo(reply);BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8),104);BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(32),revision);reply.AsSpan(40,8).Clear();
            if(command==DriverCommand.Stop&&RejectStop)BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(48),0x80000011);
            if(command==DriverCommand.Activate&&RejectActivation)BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(48),0xC00000BB);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(52),(uint)(stopped?ExperimentalDriverState.Stopped:revision>0?ExperimentalDriverState.Experimental:staged>0?ExperimentalDriverState.Staged:ExperimentalDriverState.Idle));BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(56),7);BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(64),staged);DailyDriverWire.TokenBytes(WrongToken?Guid.NewGuid():token).CopyTo(reply,72);DailyDriverWire.TokenBytes(candidate).CopyTo(reply,88);return new(true,0,reply,104);
        }
        public void Dispose()=>Disposed=true;
    }
}
