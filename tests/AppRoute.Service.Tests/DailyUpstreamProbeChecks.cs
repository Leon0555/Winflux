using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyUpstreamProbeChecks
{
    private const string Owner="S-1-5-21-101-202-303-1001";
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"upstream-probe-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            foreach(bool socks in new[]{false,true})
            foreach(string address in new[]{"127.0.0.1","localhost"})
            {
                using var listener=Listen();using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var f=Fixture(Path.Combine(root,"success-"+socks+"-"+address),listener,socks,new DailyUpstreamProbe(ReadMarker),address:address);byte[] state=DailyStore.Bytes(f.Store.Read());
                var server=Serve(listener,socks,1,false,false,deadline.Token);var request=Test(f.Upstream.Id,1);var before=DateTimeOffset.UtcNow;
                var response=await f.Broker.HandleAsync(request,Owner);var result=Result(response);
                Check(response.Success&&DailyRoutingValidation.IsValidTestResult(result)&&DailyRoutingValidation.IsCurrentTestResult(result,f.Upstream,1)&&result.Outcome==DailyTestOutcome.Succeeded&&result.TestedAt>=before,"saved HTTP/SOCKS endpoint is probed through original connector and returns contract-valid bound result");
                Check(response.Payload!.Value.GetProperty("outcome").GetString()=="Succeeded"&&result.ReasonCode is null,"wire outcome uses frozen strict string enum without exception details");
                await server.WaitAsync(TimeSpan.FromSeconds(3));Check(state.SequenceEqual(DailyStore.Bytes(f.Store.Read())),"successful probe changes no engine/configuration/active state");
                var replay=await f.Broker.HandleAsync(request,Owner);var reopened=new DailyBroker(Owner,new DailyStore(f.Path,Owner),probe:new DailyUpstreamProbe(ReadMarker));
                var reopenedReplay=await reopened.HandleAsync(request,Owner);
                Check(DailyStore.Bytes(response).SequenceEqual(DailyStore.Bytes(replay))&&DailyStore.Bytes(response).SequenceEqual(DailyStore.Bytes(reopenedReplay))&&!listener.Pending(),"completed request is replayed from protected store including fresh broker without another connection");
                using var document=JsonDocument.Parse(request);var original=document.RootElement;var id=original.GetProperty("requestId").GetGuid();
                Check((await f.Broker.HandleAsync(Test(f.Upstream.Id,2,id),Owner)).Error?.Code=="request_id_conflict","completed request ID cannot be reused with changed fingerprint");
            }
            using(var listener=Listen())
            {
                var f=Fixture(Path.Combine(root,"reject-input"),listener,false,new DailyUpstreamProbe(ReadMarker));byte[] state=DailyStore.Bytes(f.Store.Read());
                Check((await f.Broker.HandleAsync(Test(f.Upstream.Id,1),"S-1-5-18")).Error?.Code=="unauthorized","other owner is rejected before probe or ledger mutation");
                Check((await f.Broker.HandleAsync(Test(f.Upstream.Id,2),Owner)).Error?.Code=="revision_conflict","wrong saved revision rejected before socket creation");
                Check((await f.Broker.HandleAsync(Test(Guid.NewGuid(),1),Owner)).Error?.Code=="upstream_not_found","unsaved upstream identity rejected");
                foreach(object invalid in new object[]{new{upstreamId=f.Upstream.Id,expectedSavedRevision=1,target="example.com"},new{upstreamId=f.Upstream.Id,expectedSavedRevision=1,ipv4="127.0.0.1",port=80},new{upstreamId=Guid.Empty,expectedSavedRevision=1},new{upstreamId=f.Upstream.Id,expectedSavedRevision=0}})
                    Check((await f.Broker.HandleAsync(Request("test_upstream",invalid),Owner)).Error?.Code=="invalid_request","arbitrary target/endpoint or invalid reference fields rejected by strict payload");
                Check((await f.Broker.HandleAsync(Request("test_upstream","example.com"),Owner)).Error?.Code=="invalid_request","non-object payload rejected without entering engine error recovery");
                Check(!listener.Pending()&&state.SequenceEqual(DailyStore.Bytes(f.Store.Read())),"all refused inputs leave endpoint uncontacted and state unchanged");
            }
            foreach (int status in new[] { 403, 407 })
            using(var listener=Listen())using(var unused=Listen())using(var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var f=Fixture(Path.Combine(root,"failed-"+status),listener,false,new DailyUpstreamProbe(ReadMarker));var config=f.Store.Read().SavedConfiguration!;var other=f.Upstream with{Id=Guid.NewGuid(),Port=Port(unused),Name="other"};f.Store.WriteState(f.Store.Read() with{SavedConfiguration=config with{Upstreams=[f.Upstream,other]}});
                byte[] state=DailyStore.Bytes(f.Store.Read());var server=Serve(listener,false,1,true,false,deadline.Token,status);var result=Result(await f.Broker.HandleAsync(Test(f.Upstream.Id,1),Owner));await server.WaitAsync(TimeSpan.FromSeconds(3));
                Check(result.Outcome==DailyTestOutcome.Failed&&result.ReasonCode==(status==407?"probe_auth_failed":"probe_connect_failed")&&!unused.Pending(),$"proxy CONNECT {status} classified without other-upstream or Direct fallback");
                Check(state.SequenceEqual(DailyStore.Bytes(f.Store.Read()))&&!DailyStore.Bytes(result).AsSpan().Contains((byte)'\n'),"failure result has fixed reason and preserves current state");
            }
            using(var listener=Listen())using(var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                // Default TLS code sees a local TLS fatal alert before any certificate/network lookup.
                var f=Fixture(Path.Combine(root,"tls"),listener,false,new DailyUpstreamProbe());var server=Serve(listener,false,1,false,true,deadline.Token);
                var result=Result(await f.Broker.HandleAsync(Test(f.Upstream.Id,1),Owner));await server.WaitAsync(TimeSpan.FromSeconds(3));
                Check(result.Outcome==DailyTestOutcome.Failed&&result.ReasonCode is "probe_tls_failed" or "probe_io_failed","production verifier requires target TLS rather than labelling CONNECT alone successful");
            }
            using(var listener=Listen())using(var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var f=Fixture(Path.Combine(root,"timeout"),listener,false,new DailyUpstreamProbe(async(stream,stop)=>{await ReadMarker(stream,stop);await Task.Delay(Timeout.Infinite,stop);}));
                var server=Serve(listener,false,1,false,false,deadline.Token);var watch=Stopwatch.StartNew();var result=Result(await f.Broker.HandleAsync(Test(f.Upstream.Id,1),Owner));await server.WaitAsync(TimeSpan.FromSeconds(3));
                Check(result.Outcome==DailyTestOutcome.Unavailable&&result.ReasonCode=="probe_timeout"&&watch.Elapsed<TimeSpan.FromSeconds(4.5),"production three-second total budget returns structured probe_timeout before client five-second deadline and closes tunnel");
            }
            using(var listener=Listen())using(var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                int entered=0;var both=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var f=Fixture(Path.Combine(root,"concurrency"),listener,false,new DailyUpstreamProbe(async(stream,stop)=>{await ReadMarker(stream,stop);if(Interlocked.Increment(ref entered)==2)both.SetResult();await release.Task.WaitAsync(stop);}));
                var server=Serve(listener,false,2,false,false,deadline.Token);byte[] one=Test(f.Upstream.Id,1),two=Test(f.Upstream.Id,1);var first=f.Broker.HandleAsync(one,Owner);var second=f.Broker.HandleAsync(two,Owner);await both.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var duplicate=f.Broker.HandleAsync(one,Owner);using var doc=JsonDocument.Parse(one);Guid id=doc.RootElement.GetProperty("requestId").GetGuid();
                Check((await f.Broker.HandleAsync(Test(f.Upstream.Id,2,id),Owner)).Error?.Code=="request_id_conflict","in-flight request ID fingerprint cannot change");
                Check((await f.Broker.HandleAsync(Request("save",new DailySavePayload(1,f.Store.Read().SavedConfiguration!),id),Owner)).Error?.Code=="request_id_conflict","another mutation cannot steal in-flight test request ID");
                Check((await f.Broker.HandleAsync(Test(f.Upstream.Id,1),Owner)).Error?.Code=="busy"&&!listener.Pending(),"third distinct concurrent probe refused without opening third tunnel");
                Check(!duplicate.IsCompleted&&entered==2,"same in-flight request shares original probe rather than a new slot/socket");
                release.SetResult();var replies=await Task.WhenAll(first,second,duplicate).WaitAsync(TimeSpan.FromSeconds(3));await server.WaitAsync(TimeSpan.FromSeconds(3));
                Check(replies.All(r=>Result(r).Outcome==DailyTestOutcome.Succeeded)&&DailyStore.Bytes(replies[0]).SequenceEqual(DailyStore.Bytes(replies[2])),"shared original reply is exact and both admitted probes complete");
            }
            using(var old=Listen())using(var edited=Listen())using(var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var f=Fixture(Path.Combine(root,"edit"),old,false,new DailyUpstreamProbe(async(stream,stop)=>{await ReadMarker(stream,stop);entered.SetResult();await release.Task.WaitAsync(stop);}));
                var server=Serve(old,false,1,false,false,deadline.Token);byte[] request=Test(f.Upstream.Id,1);var pending=f.Broker.HandleAsync(request,Owner);await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var changed=f.Store.Read().SavedConfiguration! with{Upstreams=[f.Upstream with{Port=Port(edited)}]};
                var save=await f.Broker.HandleAsync(Request("save",new DailySavePayload(1,changed)),Owner);
                Check(save.Success&&f.Store.Read().SavedRevision==2&&!pending.IsCompleted,"ordinary Save proceeds while network probe is held outside broker state lock");
                var stateAfterSave=DailyStore.Bytes(f.Store.Read());release.SetResult();var response=await pending.WaitAsync(TimeSpan.FromSeconds(3));var result=Result(response);await server.WaitAsync(TimeSpan.FromSeconds(3));
                Check(result.SavedRevision==1&&result.Port==Port(old)&&result.Outcome==DailyTestOutcome.Succeeded&&!DailyRoutingValidation.IsCurrentTestResult(result,changed.Upstreams[0],2),"late result stays pinned to original endpoint/revision and cannot label edited endpoint healthy");
                Check(stateAfterSave.SequenceEqual(DailyStore.Bytes(f.Store.Read()))&&!edited.Pending(),"probe completion never overwrites newer saved state or follows edited endpoint");
                var lateReplay=await f.Broker.HandleAsync(request,Owner);
                Check(DailyStore.Bytes(response).SequenceEqual(DailyStore.Bytes(lateReplay))&&!old.Pending(),"late request replay keeps original bound result instead of retesting newer configuration");
            }
            using(var listener=Listen())using(var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var f=Fixture(Path.Combine(root,"running"),listener,true,new DailyUpstreamProbe(ReadMarker),true);byte[] before=DailyStore.Bytes(f.Store.Read());var server=Serve(listener,true,1,false,false,deadline.Token);
                Check(Result(await f.Broker.HandleAsync(Test(f.Upstream.Id,1),Owner)).Outcome==DailyTestOutcome.Succeeded&&before.SequenceEqual(DailyStore.Bytes(f.Store.Read())),"running state/active publication and native Apply gate are independent of upstream test");await server.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} UPSTREAM PROBE CHECKS PASSED; actual v3 broker/store/HTTP CONNECT/SOCKS5 connector with loopback proxies and substituted positive target response; no external network/process/SCM/device/WFP.");
    }
    internal static async Task ReadMarker(Stream stream,CancellationToken stop){byte[] value=new byte[1];await stream.ReadExactlyAsync(value,stop);if(value[0]!=77)throw new InvalidDataException();}
    private static TcpListener Listen(){var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();return listener;}
    private static int Port(TcpListener listener)=>((IPEndPoint)listener.LocalEndpoint).Port;
    private static byte[] Request(string operation,object payload,Guid? id=null)=>DailyStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=id??Guid.NewGuid(),Operation=operation,Payload=JsonSerializer.SerializeToElement(payload,DailyStore.Json)});
    private static byte[] Test(Guid upstream,long revision,Guid? id=null)=>Request("test_upstream",new DailyTestUpstreamPayload(upstream,revision),id);
    private static DailyTestUpstreamResult Result(ExperimentalResponse response){if(!response.Success)throw new Exception("probe error "+response.Error?.Code);return DailyRoutingProtocol.Parse<DailyTestUpstreamResult>(Encoding.UTF8.GetBytes(response.Payload!.Value.GetRawText()));}
    private static (DailyBroker Broker,DailyStore Store,DailyUpstream Upstream,string Path) Fixture(string folder,TcpListener listener,bool socks,DailyUpstreamProbe probe,bool running=false,string address="127.0.0.1")
    {
        Directory.CreateDirectory(folder);string path=System.IO.Path.Combine(folder,"experiment.db");var store=DailyStore.CreateOffline(path,Owner);var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="saved",Kind=socks?ExperimentalProxyKind.Socks5:ExperimentalProxyKind.HttpConnect,Ipv4=address,Port=Port(listener)};
        var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
        var state=store.Read() with{SavedRevision=1,SavedConfiguration=config};if(running)state=state with{State=ExperimentalRunState.Running,RunId=Guid.NewGuid(),ActiveConfiguration=config,ActiveSavedRevision=1,ActivePublicationId=Guid.NewGuid(),NativeRevision=1};store.WriteState(state);
        return(new DailyBroker(Owner,store,new NoEngine(),running,probe),store,upstream,path);
    }
    internal static async Task Serve(TcpListener listener,bool socks,int accepts,bool reject,bool tlsAlert,CancellationToken stop,int status=407)
    {
        var tasks=new List<Task>();for(int i=0;i<accepts;i++)tasks.Add(Handle(await listener.AcceptTcpClientAsync(stop)));await Task.WhenAll(tasks);
        async Task Handle(TcpClient peer)
        {
            using(peer)
            {
                var stream=peer.GetStream();byte[] bytes=new byte[1024];
                if(socks)
                {
                    await stream.ReadExactlyAsync(bytes.AsMemory(0,3),stop);if(!bytes.AsSpan(0,3).SequenceEqual(new byte[]{5,1,0}))throw new InvalidDataException();await stream.WriteAsync(new byte[]{5,0},stop);
                    await stream.ReadExactlyAsync(bytes.AsMemory(0,5),stop);if(!bytes.AsSpan(0,4).SequenceEqual(new byte[]{5,1,0,3}))throw new InvalidDataException();int count=bytes[4];await stream.ReadExactlyAsync(bytes.AsMemory(0,count+2),stop);
                    if(Encoding.ASCII.GetString(bytes,0,count)!=DailyUpstreamProbe.TargetHost||((bytes[count]<<8)|bytes[count+1])!=DailyUpstreamProbe.TargetPort)throw new InvalidDataException("Unexpected fixed probe target.");
                    await stream.WriteAsync(new byte[]{5,(byte)(reject?5:0),0,1,127,0,0,1,0,80},stop);
                }
                else
                {
                    int used=0;while(used<bytes.Length){await stream.ReadExactlyAsync(bytes.AsMemory(used++,1),stop);if(used>=4&&bytes[used-4]==13&&bytes[used-3]==10&&bytes[used-2]==13&&bytes[used-1]==10)break;}
                    if(!Encoding.ASCII.GetString(bytes,0,used).StartsWith("CONNECT example.com:443 HTTP/1.1\r\n",StringComparison.Ordinal))throw new InvalidDataException("Unexpected fixed probe target.");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reject?$"HTTP/1.1 {status} secret-credential-details\r\n\r\n":"HTTP/1.1 200 OK\r\n\r\n"),stop);
                }
                if(!reject)
                {
                    if(tlsAlert){await stream.ReadExactlyAsync(bytes.AsMemory(0,1),stop);await stream.WriteAsync(new byte[]{21,3,3,0,2,2,40},stop);}
                    else await stream.WriteAsync(new byte[]{77},stop);
                }
                try{while(await stream.ReadAsync(bytes,stop)!=0){}}catch(IOException error)when(error.InnerException is SocketException{SocketErrorCode:SocketError.ConnectionReset}){}
            }
        }
    }
    private sealed class NoEngine:IDailyRuntime
    {public bool NativeGateVerified=>true;public bool IsNativeLinked=>true;public DailyPublication Prepare(DailyConfiguration c,DailyRoutingState s,long r)=>throw new Exception("Probe invoked engine.");public Task<DailyPublishOutcome> PublishAsync(DailyPublication p,DailyRoutingState s,Func<bool> stop)=>throw new Exception("Probe invoked engine.");public Task<bool> StopAsync()=>throw new Exception("Probe invoked engine.");}
}
