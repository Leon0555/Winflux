using System.Reflection;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyRecentConnectionChecks
{
    internal static async Task RunAsync(bool integration=true)
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        const string owner="S-1-5-21-101-202-303-1001";string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"recent-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            string path=Path.Combine(root,"experiment.db");var store=DailyStore.CreateOffline(path,owner);var ring=new DailyRecentConnections();var broker=new DailyBroker(owner,store,recent:ring);Guid run=Guid.NewGuid(),instance=Guid.NewGuid();
            var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="fixture",Kind=ExperimentalProxyKind.Socks5,Ipv4="192.0.2.5",Port=1080};var a=new DailyRoute(Guid.NewGuid(),upstream,@"C:\Apps\a.exe");var b=new DailyRoute(Guid.NewGuid(),upstream with{Id=Guid.NewGuid()},@"C:\Apps\b.exe");
            var brief=new DailyRecentConnections();brief.Attach(run,instance);var briefGate=typeof(DailyRecentConnections).GetField("sync",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(brief)!;
            var producer=new Thread(()=>brief.Record(run,instance,a,true));bool observed;
            lock(briefGate)
            {
                producer.Start();observed=SpinWait.SpinUntil(()=> (producer.ThreadState&(ThreadState.WaitSleepJoin|ThreadState.Stopped))!=0,TimeSpan.FromSeconds(2));
            }
            Check(observed&&producer.Join(TimeSpan.FromSeconds(2)),"controlled producer completes after short competing lock is released");
            var captured=brief.Read(new(null,null,10));Check(captured.Availability==DailyConnectionAvailability.Available&&captured.Connections.Count==1&&captured.ThroughSequence==1,"short lock overlap retains the real record and collection availability");
            var concurrent=new DailyRecentConnections();concurrent.Attach(run,instance);
            using(var ready=new CountdownEvent(9))using(var start=new ManualResetEventSlim())
            {
                var producers=Enumerable.Range(0,9).Select(i=>new Thread(()=>{ready.Signal();start.Wait();concurrent.Record(run,instance,i%2==0?a:b,true);})).ToArray();
                foreach(var thread in producers)thread.Start();bool allReady=ready.Wait(TimeSpan.FromSeconds(2));start.Set();bool finished=true;foreach(var thread in producers)finished&=thread.Join(TimeSpan.FromSeconds(2));
                Check(allReady&&finished,"nine simultaneous recording producers complete without a collector or network");
            }
            var nine=concurrent.Read(new(null,null,100));Check(nine.Availability==DailyConnectionAvailability.Available&&nine.Connections.Count==9&&nine.ThroughSequence==9&&nine.Connections.Select(r=>r.Sequence).Distinct().Count()==9,"short concurrent handshake-result records retain all nine unique sequences and availability");
            byte[] Request(string operation,object payload,Guid? id=null)=>DailyStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=id??Guid.NewGuid(),Operation=operation,Payload=JsonSerializer.SerializeToElement(payload,DailyStore.Json)});
            DailyConnectionsResult Get(Guid? rule=null,Guid? proxy=null,int limit=100)
            {var response=broker.Handle(Request("get_connections",new DailyGetConnectionsPayload(rule,proxy,limit)),owner);if(!response.Success)throw new InvalidDataException();return DailyRoutingProtocol.Parse<DailyConnectionsResult>(Encoding.UTF8.GetBytes(response.Payload!.Value.GetRawText()));}
            var empty=Get();Check(empty.Availability==DailyConnectionAvailability.Unavailable&&empty.Epoch!=Guid.Empty&&empty.ThroughSequence==0&&empty.Connections.Count==0,"unattached source is Unavailable, not a fabricated healthy empty collection");
            ring.Attach(run,instance);Check(Get().Availability==DailyConnectionAvailability.Available&&Get().ThroughSequence==0,"attached controlled source starts empty with nonzero epoch and zero watermark");
            // Ring logic fixtures only; real handshake evidence is the integration case below.
            for(int i=0;i<1005;i++)ring.Record(run,instance,i%2==0?a:b,true);
            var limited=Get(limit:3);Check(limited.Connections.Count==3&&limited.ThroughSequence==1005&&limited.Connections.Select(c=>c.Sequence).SequenceEqual(new long[]{1005,1004,1003}),"bounded query returns newest records in descending sequence with global watermark");
            var filtered=Get(a.RuleId,a.Upstream.Id,100);Check(filtered.Connections.Count==100&&filtered.Connections.All(c=>c.RuleId==a.RuleId&&c.UpstreamId==a.Upstream.Id)&&filtered.ThroughSequence==1005,"combined filters and result limit preserve global sequence");
            var all=ring.Read(new(null,null,1000));Check(all.Connections.Count==1000&&all.Connections[^1].Sequence==6,"ring evicts oldest above capacity 1000 without reusing sequence");
            foreach(object invalid in new object[]{new{ruleId=(Guid?)null,upstreamId=(Guid?)null,limit=101},new{ruleId=(Guid?)null,upstreamId=(Guid?)null,limit=0},new{ruleId=Guid.Empty,upstreamId=(Guid?)null,limit=1},new{upstreamId=(Guid?)null,limit=1},new{ruleId=(Guid?)null,upstreamId=(Guid?)null,limit=1,target="secret"}})
                Check(broker.Handle(Request("get_connections",invalid),owner).Error?.Code=="invalid_request","query strictly rejects invalid bounds, missing fields or unapproved data");
            Check(broker.Handle(Request("get_connections",new DailyGetConnectionsPayload(null,null,1)),"S-1-5-18").Error?.Code=="unauthorized","different owner cannot read records");
            var before=DailyStore.Bytes(store.Read());var id=Guid.NewGuid();var clear=Request("clear_connections",new DailyClearConnectionsPayload(limited.Epoch,1003),id);var receipt=broker.Handle(clear,owner);
            Check(receipt.Success&&Get().Connections.Count==2&&Get().Connections.All(c=>c.Sequence>1003),"clear applies only through queried watermark");
            ring.Record(run,instance,a,false);Check(Get().Connections[0].Sequence==1006&&Get().Connections[0].Outcome==DailyConnectionOutcome.Failed,"subsequent records remain monotonic after clear");
            var replay=broker.Handle(clear,owner);Check(DailyStore.Bytes(receipt).SequenceEqual(DailyStore.Bytes(replay))&&Get().Connections.Count==3,"persistent same-ID clear replay retains later records");
            Check(broker.Handle(Request("clear_connections",new DailyClearConnectionsPayload(limited.Epoch,1003)),owner).Success&&Get().Connections.Count==3,"new-ID duplicate watermark also retains later records");
            Check(broker.Handle(Request("clear_connections",new DailyClearConnectionsPayload(limited.Epoch,1006),id),owner).Error?.Code=="request_id_conflict","clear ID cannot be reused for wider deletion");
            Check(broker.Handle(Request("clear_connections",new DailyClearConnectionsPayload(Guid.NewGuid(),1006)),owner).Error?.Code=="epoch_conflict"&&Get().Connections.Count==3,"wrong epoch refuses without deleting current records");
            Check(broker.Handle(Request("clear_connections",new DailyClearConnectionsPayload(limited.Epoch,1007)),owner).Error?.Code=="invalid_watermark","future watermark is refused");
            Check(broker.Handle(Request("clear_connections",new DailyClearConnectionsPayload(limited.Epoch,1006)),"S-1-5-18").Error?.Code=="unauthorized"&&Get().Connections.Count==3,"different owner cannot clear records");
            Check(broker.Handle(Request("clear_connections",new DailyClearConnectionsPayload(limited.Epoch,1006)),owner).Success&&Get().Connections.Count==0&&Get().ThroughSequence==0,"cleared empty collection reports zero watermark");
            ring.Record(run,instance,a,true);Check(Get().Connections[0].Sequence==1007,"clear-all does not reset or reuse positive sequence");
            Check(before.SequenceEqual(DailyStore.Bytes(store.Read())),"query and clear do not change persisted engine/configuration state");
            var fresh=new DailyRecentConnections();Guid freshRun=Guid.NewGuid(),freshInstance=Guid.NewGuid();fresh.Attach(freshRun,freshInstance);fresh.Record(freshRun,freshInstance,a,true);var restarted=new DailyBroker(owner,new DailyStore(path,owner),recent:fresh);
            var oldReceipt=restarted.Handle(clear,owner);Check(DailyStore.Bytes(oldReceipt).SequenceEqual(DailyStore.Bytes(receipt))&&fresh.Read(new(null,null,1)).Epoch!=limited.Epoch&&fresh.Read(new(null,null,1)).Connections.Count==1,"broker restart changes collection epoch and replays old receipt without clearing new epoch");
            ring.Detach(run,instance);ring.Attach(Guid.NewGuid(),Guid.NewGuid());Check(Get().Connections.Count==1,"normal source handoff retains bounded recent history");
            var gate=typeof(DailyRecentConnections).GetField("sync",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(ring)!;var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder=Task.Run(()=>{lock(gate){entered.SetResult();release.Task.GetAwaiter().GetResult();}});await entered.Task;
            var watch=System.Diagnostics.Stopwatch.StartNew();ring.Record(run,instance,a,true);ring.Detach(run,instance);ring.Attach(run,instance);watch.Stop();release.SetResult();await holder;
            Check(watch.Elapsed<TimeSpan.FromSeconds(1)&&Get().Availability==DailyConnectionAvailability.Unavailable&&Get().Connections.Count==0,"long capture contention stays bounded and reports Unavailable rather than silent record loss");
            var overflow=new DailyRecentConnections();overflow.Attach(run,instance);var epoch=overflow.Read(new(null,null,1)).Epoch;typeof(DailyRecentConnections).GetField("sequence",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(overflow,long.MaxValue);overflow.Record(run,instance,a,true);var over=overflow.Read(new(null,null,1));
            Check(over.Epoch!=epoch&&over.ThroughSequence==0&&over.Availability==DailyConnectionAvailability.Unavailable&&over.Connections.Count==0,"sequence exhaustion rejects record and rotates epoch instead of wrapping");
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} RECENT COLLECTION LOGIC CHECKS PASSED; local ring fixtures and SQLite, not business traffic evidence.");
        if(integration)await DailyApplyIntegrationChecks.RunAsync(capture:true);
    }
}
