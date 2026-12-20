using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyWorkerChannelChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"channel-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            foreach(int mode in new[]{0,1,2})
            {
                bool eof=mode==1;
                using var lateGate=new ManualResetEventSlim();
                using var a=new TcpListener(IPAddress.Loopback,0);using var b=new TcpListener(IPAddress.Loopback,0);a.Start();b.Start();
                using var f=new Fixture(Path.Combine(root,"full-"+mode),Port(a),mask:mode==0?15u:7u);
                var ready=await f.Router.ReadObservationAsync(f.Output).WaitAsync(TimeSpan.FromSeconds(5));
                var initial=f.Host.RoutePublication!;int port=f.Host.ListenerEndpoint!.Port;
                Check(ready.Kind=="ready"&&ready.Daily!.PublicationId==initial.Token&&ready.Daily.NativeCapabilities==(mode==0?15u:7u),"managed worker emits first original tuple");
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var serverA=Echo(a,false,(byte)'A',deadline.Token);using var old=new TcpClient();await old.ConnectAsync(f.Host.ListenerEndpoint!,deadline.Token);
                var oldStream=old.GetStream();byte[] one=new byte[1];await oldStream.ReadExactlyAsync(one,deadline.Token);Check(one[0]=='A',"original relay established on A before private command");
                var command=f.Prepare(Port(b));byte[] body=RoutingStore.Bytes(command);var reply=f.Router.Register(body,out bool fresh);Check(fresh,"broker ledger registers candidate before write");
                if(mode==2)f.Native.StageGate=lateGate;
                await BrokerPrivateFrames.WriteAsync(f.Input,command);
                var observation=f.Router.ReadObservationAsync(f.Output);
                if(mode==2)
                {
                    await f.Native.StageEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));await Task.Delay(2200);
                    Check(!reply.IsCompleted&&f.Host.RelayGateOpen&&!f.Native.Disposed,"observation timeout retains original host gate/session while Stage is pending");
                    lateGate.Set();
                }
                var result=await reply.WaitAsync(TimeSpan.FromSeconds(5));Check(result.Outcome=="NativeReadback","continuous private channel gets second-generation correlated reply");
                var heartbeat=await observation.WaitAsync(TimeSpan.FromSeconds(5));
                Check(heartbeat.Kind=="ready"&&heartbeat.ObservedNativeRevision==2&&heartbeat.Daily!.SavedRevision==2&&heartbeat.Daily.PublicationId==command.Candidate.PublicationId&&heartbeat.Daily.ListenerPort==port,"heartbeat reads one complete second-generation tuple on same listener");
                Check(f.Host.ListenerEndpoint!.Port==port&&f.Opens==1&&f.Native.Threads.Distinct().Count()==1,"publish and periodic Query use original listener/device/control thread");
                await oldStream.WriteAsync(new byte[]{42},deadline.Token);await oldStream.ReadExactlyAsync(one,deadline.Token);Check(one[0]==42,"private host publication preserves established old relay ownership");
                var serverB=Echo(b,true,(byte)'B',deadline.Token);using var next=new TcpClient();await next.ConnectAsync(f.Host.ListenerEndpoint!,deadline.Token);await next.GetStream().ReadExactlyAsync(one,deadline.Token);Check(one[0]=='B',"same listener new context selects new SOCKS5 upstream");
                Check(f.Host.TrackedSocketCount==5&&f.Host.RelayGateOpen,"same registry retains listener plus both relay socket pairs");
                if(eof)f.Input.End();else await BrokerPrivateFrames.WriteAsync(f.Input,new WorkerCommand("stop",f.Run,null,null));
                var terminal=await f.Router.ReadObservationAsync(f.Output).WaitAsync(TimeSpan.FromSeconds(5));int exit=await f.RunTask.WaitAsync(TimeSpan.FromSeconds(5));
                Check(exit==0&&terminal.Kind=="terminal"&&terminal.ObservedNativeRevision==2&&terminal.Daily!.PublicationId==command.Candidate.PublicationId,"Stop/EOF terminal uses current owner publication rather than first token");
                Check(f.Native.StopRevision==2&&f.Host.NativeStopConfirmed&&f.Native.Disposed&&f.Host.OpenSocketCount==0,"original Stop verifies latest native revision and releases owned sockets/session");
                await Task.WhenAll(serverA,serverB).WaitAsync(TimeSpan.FromSeconds(3));
            }
            using(var f=new Fixture(Path.Combine(root,"pending"),1080))
            using(var gate=new ManualResetEventSlim())
            {
                await f.Router.ReadObservationAsync(f.Output).WaitAsync(TimeSpan.FromSeconds(5));f.Native.StageGate=gate;
                var command=f.Prepare(1081);var task=f.Router.Register(RoutingStore.Bytes(command),out _);await BrokerPrivateFrames.WriteAsync(f.Input,command);
                var read=f.Router.ReadObservationAsync(f.Output);await f.Native.StageEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(2200);Check(!task.IsCompleted&&!read.IsCompleted&&!f.Native.Disposed&&!f.Host.Completion.IsCompleted,"Pending reply is demultiplexed without EOF/cancelling original blocked Stage");
                await BrokerPrivateFrames.WriteAsync(f.Input,new WorkerCommand("stop",f.Run,null,null));
                for(int i=0;i<50&&f.Host.RelayGateOpen;i++)await Task.Delay(10);
                Check(!f.Host.RelayGateOpen&&!f.Host.Completion.IsCompleted&&!f.Native.Disposed,"reader latches Stop independently while same control call is blocked");
                gate.Set();var value=await task.WaitAsync(TimeSpan.FromSeconds(5));Check(value.Outcome=="StopPending"&&f.Native.Activations==1,"late original reply retains Stage-veto StopPending without second activation");
                var terminal=await read.WaitAsync(TimeSpan.FromSeconds(5));Check(terminal.Kind=="terminal"&&terminal.ObservedNativeRevision==1&&await f.RunTask.WaitAsync(TimeSpan.FromSeconds(5))==0&&f.Host.NativeStopConfirmed&&f.Native.StopRevision==1,"same-session confirmed staged veto stops old active once and exits worker normally");
            }
            // Operation Unknown is not fatal channel Unknown and retains original host/old sockets.
            using(var upstream=new TcpListener(IPAddress.Loopback,0))
            {
            upstream.Start();
            using(var f=new Fixture(Path.Combine(root,"unknown"),Port(upstream)))
            {
                await f.Router.ReadObservationAsync(f.Output).WaitAsync(TimeSpan.FromSeconds(5));
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(8));var echo=Echo(upstream,false,(byte)'A',deadline.Token);
                using var old=new TcpClient();await old.ConnectAsync(f.Host.ListenerEndpoint!,deadline.Token);byte[] one=new byte[1];await old.GetStream().ReadExactlyAsync(one,deadline.Token);
                f.Native.LoseSecondActivate=true;
                var command=f.Prepare(1081);var task=f.Router.Register(RoutingStore.Bytes(command),out _);await BrokerPrivateFrames.WriteAsync(f.Input,command);
                var read=f.Router.ReadObservationAsync(f.Output);var value=await task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(value.Outcome=="Unknown"&&!f.Host.Completion.IsCompleted&&!f.Native.Disposed&&!f.Host.RelayGateOpen,"operation Unknown closes new admission but retains original worker/listener/session");
                Check(!read.IsCompleted,"operation Unknown is not emitted as fatal observation or EOF");
                await old.GetStream().WriteAsync(new byte[]{45},deadline.Token);await old.GetStream().ReadExactlyAsync(one,deadline.Token);Check(one[0]==45&&f.Host.TrackedSocketCount==3,"publication Unknown preserves established original relay while admission is paused");
                await BrokerPrivateFrames.WriteAsync(f.Input,new WorkerCommand("stop",f.Run,null,null));await read.WaitAsync(TimeSpan.FromSeconds(5));Check(await f.RunTask.WaitAsync(TimeSpan.FromSeconds(5))==1,"explicit Stop after unknown remains conservative");await echo.WaitAsync(TimeSpan.FromSeconds(3));
            }
            }
            // Router strict correlation and retained late result, independent of process launch.
            using(var f=new Fixture(Path.Combine(root,"router"),1080))
            {
                await f.Router.ReadObservationAsync(f.Output).WaitAsync(TimeSpan.FromSeconds(5));var command=f.Prepare(1081);var body=RoutingStore.Bytes(command);
                var router=new DailyWorkerReplyRouter(f.Run);var retained=router.Register(body,out _);Check(ReferenceEquals(retained,router.Register(body,out bool fresh))&&!fresh,"broker duplicate request retains original task without resend");
                using var stream=new MemoryStream();await BrokerPrivateFrames.WriteAsync(stream,DailyWorkerPublication.Reply(command,"Pending"));await BrokerPrivateFrames.WriteAsync(stream,DailyWorkerPublication.Reply(command,"NativeReadback"));await BrokerPrivateFrames.WriteAsync(stream,DailyWorkerPublication.Reply(command,"Pending"));await BrokerPrivateFrames.WriteAsync(stream,new BrokerWorkerObservation("ready",f.Run,2,true,false,false,false,null,new(f.Instance,command.Candidate.PublicationId,2,12345)));stream.Position=0;
                var observation=await router.ReadObservationAsync(stream);Check(observation.Kind=="ready"&&(await retained).Outcome=="NativeReadback","pending then late result and stale progress are separated without downgrading final result");
                foreach(var wrong in new[]{DailyWorkerPublication.Reply(command,"NativeReadback") with{PublicationId=Guid.NewGuid()},DailyWorkerPublication.Reply(command,"Unknown") with{RequestId=Guid.NewGuid()},DailyWorkerPublication.Reply(command,"Unknown")})
                {
                    using var bad=new MemoryStream();await BrokerPrivateFrames.WriteAsync(bad,wrong);bad.Position=0;bool refused=false;try{await router.ReadObservationAsync(bad);}catch(InvalidDataException){refused=true;}Check(refused,"wrong or conflicting private receipt fails closed");
                }
                var unresolved=new DailyWorkerReplyRouter(f.Run);var pending=unresolved.Register(body,out _);unresolved.Close();Check((await pending).Outcome=="Unknown","original output closure resolves unobserved publication to Unknown without replay");
                // Queue close completes only undispatched work, never invents native completion.
                var queue=new DailyHostPublicationQueue();var queued=queue.Submit(body);Check(ReferenceEquals(queued,queue.Submit(body)),"queued duplicate has one retained task");
                bool conflict=false;try{_=queue.Submit(RoutingStore.Bytes(command with{RequestId=Guid.NewGuid()}));}catch(InvalidOperationException){conflict=true;}Check(conflict&&!queued.IsCompleted,"bounded original queue refuses overlapping candidate without losing retained work");
                bool changed=false;try{_=queue.Submit(RoutingStore.Bytes(command with{Candidate=command.Candidate with{SavedRevision=3}}));}catch(InvalidDataException){changed=true;}Check(changed,"queued request ID cannot be reused with changed content");
                queue.Close();Check((await queued).Outcome=="StopPending","Stop closes undispatched queue with no native dispatch");
                int count=0,stops=0,unknowns=0;using var flood=new MemoryStream();
                for(int i=0;i<65;i++)await BrokerPrivateFrames.WriteAsync(flood,command with{RequestId=Guid.NewGuid()});flood.Position=0;
                var bounded=new DailyWorkerCommandReader(f.Run,b=>{count++;return Task.FromResult(DailyWorkerPublication.Reply(DailyWorkerPublication.ParseCommand(b),"Refused"));},_=>Task.CompletedTask,()=>stops++,()=>{unknowns++;return Task.CompletedTask;});await bounded.RunAsync(flood);await bounded.DrainAsync();
                Check(count==64&&stops==1&&unknowns==1,"continuous reader enforces fixed per-run command budget before extra dispatch");
                int busyRefused=0;stops=0;unknowns=0;using var busyInput=new MemoryStream();await BrokerPrivateFrames.WriteAsync(busyInput,command);await BrokerPrivateFrames.WriteAsync(busyInput,new WorkerCommand("stop",f.Run,null,null));busyInput.Position=0;
                var busyReader=new DailyWorkerCommandReader(f.Run,_=>throw new InvalidOperationException(),r=>{if(r.Outcome=="Refused")busyRefused++;return Task.CompletedTask;},()=>stops++,()=>{unknowns++;return Task.CompletedTask;});await busyReader.RunAsync(busyInput);await busyReader.DrainAsync();Check(busyRefused==1&&unknowns==0&&stops==1,"busy queue is operation Refused and reader still accepts following Stop");
                f.Input.End();await f.Router.ReadObservationAsync(f.Output).WaitAsync(TimeSpan.FromSeconds(5));await f.RunTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            // Isolated bounded reader: single legacy Stop, EOF and command budget.
            foreach(bool eof in new[]{false,true})
            {
                int stops=0,unknown=0;using var input=new MemoryStream();if(!eof)await BrokerPrivateFrames.WriteAsync(input,new WorkerCommand("stop",Guid.Parse("11111111-1111-1111-1111-111111111111"),null,null));input.Position=0;
                var reader=new DailyWorkerCommandReader(Guid.Parse("11111111-1111-1111-1111-111111111111"),_=>throw new Exception(),_=>Task.CompletedTask,()=>stops++,()=>{unknown++;return Task.CompletedTask;});await reader.RunAsync(input);await reader.DrainAsync();Check(stops==1&&unknown==0,"legacy single Stop and EOF remain normal revocation inputs");
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} DAILY WORKER CHANNEL CHECKS PASSED; memory pipes, local SQLite, fake native and loopback TCP only; no SYSTEM/SCM/device/VM/WFP.");
    }
    private static int Port(TcpListener listener)=>((IPEndPoint)listener.LocalEndpoint).Port;
    internal static async Task Echo(TcpListener listener,bool socks,byte marker,CancellationToken stop)
    {
        using var peer=await listener.AcceptTcpClientAsync(stop);var stream=peer.GetStream();byte[] bytes=new byte[1024];
        if(socks){await stream.ReadExactlyAsync(bytes.AsMemory(0,3),stop);await stream.WriteAsync(new byte[]{5,0},stop);await stream.ReadExactlyAsync(bytes.AsMemory(0,10),stop);await stream.WriteAsync(new byte[]{5,0,0,1,127,0,0,1,0,80},stop);}
        else{int n=0;while(n<1024){await stream.ReadExactlyAsync(bytes.AsMemory(n++,1),stop);if(n>=4&&bytes[n-4]==13&&bytes[n-3]==10&&bytes[n-2]==13&&bytes[n-1]==10)break;}await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"),stop);}
        await stream.WriteAsync(new[]{marker},stop);
        try{while(true){int n=await stream.ReadAsync(bytes,stop);if(n==0)break;await stream.WriteAsync(bytes.AsMemory(0,n),stop);}}catch(IOException e)when(e.InnerException is SocketException{SocketErrorCode:SocketError.ConnectionReset}){}
    }
    internal sealed class Fixture:IDisposable
    {
        internal Guid Run=Guid.NewGuid(),Instance=Guid.NewGuid();internal RoutingStore Store;internal ExperimentalIpv4Host Host;internal Native Native=new();internal int Opens;internal Pipe Input=new(),Output=new();internal DailyWorkerReplyRouter Router;internal Task<int> RunTask;
        private readonly CancellationTokenSource stop=new();private readonly byte[] sid;private readonly DriverApplicationId app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
        internal Fixture(string folder,int port,Func<Stream,Stream>? wrapOutput=null,uint mask=7)
        {
            Native.Mask=mask;Directory.CreateDirectory(folder);const string owner="S-1-5-21-101-202-303-1001";var identity=new SecurityIdentifier(owner);sid=new byte[identity.BinaryLength];identity.GetBinaryForm(sid,0);
            var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="A",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="127.0.0.1",Port=port};
            var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
            Store=RoutingStore.CreateOffline(Path.Combine(folder,"experiment.db"),owner);Store.WriteState(Store.Read() with{State=ExperimentalRunState.Starting,RunId=Run,SavedRevision=1,SavedConfiguration=config});
            ExperimentalIpv4Host? host=null;host=new(new DailyHostStart(Run,Instance,1,config,owner,Store,_=>app),()=>{Opens++;return Native;},new Redirect(()=>host!.RoutePublication!),()=>new(77,88));Host=host;Router=new(Run);RunTask=RoutingWorker.RunHostAsync(Host,Run,Input,wrapOutput?.Invoke(Output)??Output,stop,new WorkerStartupDiagnostic(),true);
        }
        internal DailyPublishCommand Prepare(int port)
        {
            var old=Host.RoutePublication!;var config=old.Configuration with{Upstreams=old.Configuration.Upstreams.Select(p=>p with{Port=port,Kind=ExperimentalProxyKind.Socks5}).ToArray()};
            var before=Store.Read() with{State=ExperimentalRunState.Running,ActiveConfiguration=old.Configuration,ActiveSavedRevision=1,ActivePublicationId=old.Token,NativeRevision=1};Store.WriteState(before);
            var candidate=new RoutePublication(Run,Instance,Guid.NewGuid(),2,2,config,sid,new(77,88,(ushort)Host.ListenerEndpoint!.Port,0),_=>app);Guid operation=Guid.NewGuid(),id=Guid.NewGuid();
            Store.Commit(id,"channel-fixture",new(){Version=new(3,0),RequestId=id,Success=true,Payload=JsonSerializer.SerializeToElement(new{},RoutingStore.Json)},before with{State=ExperimentalRunState.Unknown,SavedRevision=2,SavedConfiguration=config,ActiveConfiguration=null,ActiveSavedRevision=null,ActivePublicationId=null,NativeRevision=null,ApplyPhase=DailyApplyPhase.Applying,ApplyOperationId=operation},candidate,before);
            return new(DailyPublishCommand.CurrentSchema,Guid.NewGuid(),DailyPrepareRequest.From(candidate,operation,old.Token));
        }
        public void Dispose(){Native.StageGate?.Set();Input.End();Host.RequestStop();try{RunTask.Wait(TimeSpan.FromSeconds(5));}catch{}stop.Dispose();}
    }
    internal sealed class Native:IExperimentalDriverTransport
    {
        internal uint Mask=7;private ulong active,staged;private Guid token,candidate;private bool stopped;internal bool Disposed,LoseSecondActivate,RejectSecondStage,RejectSecondActivate;internal ulong StopRevision;internal int Activations,Aborts;internal System.Collections.Concurrent.ConcurrentBag<int> Threads=new();internal ManualResetEventSlim? StageGate;internal TaskCompletionSource StageEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DriverTransportResult Exchange(byte[] request)
        {
            Threads.Add(Environment.CurrentManagedThreadId);var command=(DriverCommand)BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(12));
            bool rejected=command==DriverCommand.Stage&&BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(32))==2&&RejectSecondStage;
            if(command==DriverCommand.Stage&&!rejected){ulong revision=BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(32));if(revision==2){StageEntered.TrySetResult();StageGate?.Wait();}staged=revision;candidate=DailyDriverWire.ReadToken(request.AsSpan(33176));}
            bool activationRejected=command==DriverCommand.Activate&&active>0&&RejectSecondActivate;
            if(command==DriverCommand.Activate&&!activationRejected){Activations++;active=staged;token=candidate;staged=0;candidate=Guid.Empty;if(active==2&&LoseSecondActivate)return new(false,31,[],0);}
            if(command==DriverCommand.Abort){Aborts++;staged=0;candidate=Guid.Empty;}
            if(command==DriverCommand.Stop){StopRevision=active;stopped=true;staged=0;candidate=Guid.Empty;}
            byte[] reply=new byte[104];request.AsSpan(0,48).CopyTo(reply);BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8),104);BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(32),active);reply.AsSpan(40,8).Clear();if(rejected||activationRejected)BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(48),activationRejected?0xC00000BBu:0xC000000Du);BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(52),(uint)(stopped?ExperimentalDriverState.Stopped:active>0?ExperimentalDriverState.Experimental:staged>0?ExperimentalDriverState.Staged:ExperimentalDriverState.Idle));BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(56),Mask);BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(64),staged);DailyDriverWire.TokenBytes(token).CopyTo(reply,72);DailyDriverWire.TokenBytes(candidate).CopyTo(reply,88);return new(true,0,reply,104);
        }
        public void Dispose()=>Disposed=true;
    }
    internal sealed class Redirect(Func<RoutePublication> publication,Func<Socket,uint>? ordinal=null):IRedirectSocketIo
    {
        public int Query(Socket socket,int code,byte[] output)
        {
            if(code==WfpRedirectMetadata.QueryRecords){new byte[]{1,2,3}.CopyTo(output,0);return 3;}
            var p=publication();byte[] context=new byte[72];BinaryPrimitives.WriteUInt32LittleEndian(context,0x31525241);BinaryPrimitives.WriteUInt16LittleEndian(context.AsSpan(4),1);BinaryPrimitives.WriteUInt16LittleEndian(context.AsSpan(6),72);BinaryPrimitives.WriteUInt64LittleEndian(context.AsSpan(8),p.NativeRevision);BinaryPrimitives.WriteUInt64LittleEndian(context.AsSpan(16),999);BinaryPrimitives.WriteUInt16LittleEndian(context.AsSpan(24),2);BinaryPrimitives.WriteUInt16BigEndian(context.AsSpan(26),443);new byte[]{203,0,113,7}.CopyTo(context,32);DailyDriverWire.TokenBytes(p.Token).CopyTo(context,48);BinaryPrimitives.WriteUInt32LittleEndian(context.AsSpan(64),ordinal?.Invoke(socket)??0);context.CopyTo(output,0);return 72;
        }
        public int Set(Socket socket,int code,byte[] bytes){if(code!=WfpRedirectMetadata.SetRecords||socket.Connected||!bytes.SequenceEqual(new byte[]{1,2,3}))throw new InvalidDataException();return 0;}
    }
    internal sealed class Pipe:Stream
    {
        private readonly Channel<byte[]> channel=Channel.CreateBounded<byte[]>(8);private byte[]? current;private int offset;
        internal void End()=>channel.Writer.TryComplete();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
        {
            if(current is null||offset==current.Length){if(!await channel.Reader.WaitToReadAsync(cancellationToken))return 0;current=await channel.Reader.ReadAsync(cancellationToken);offset=0;}
            int n=Math.Min(buffer.Length,current.Length-offset);current.AsMemory(offset,n).CopyTo(buffer);offset+=n;return n;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancellationToken=default)=>channel.Writer.WriteAsync(buffer.ToArray(),cancellationToken);
        public override Task FlushAsync(CancellationToken cancellationToken)=>Task.CompletedTask;public override void Flush(){}
        public override bool CanRead=>true;public override bool CanWrite=>true;public override bool CanSeek=>false;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] b,int o,int n)=>throw new NotSupportedException();public override void Write(byte[] b,int o,int n)=>throw new NotSupportedException();public override long Seek(long o,SeekOrigin s)=>throw new NotSupportedException();public override void SetLength(long n)=>throw new NotSupportedException();
    }
}

