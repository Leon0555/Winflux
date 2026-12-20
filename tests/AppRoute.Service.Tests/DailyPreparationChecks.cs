using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Security.Principal;
using AppRoute.Contracts;
using AppRoute.Service;
using Microsoft.Data.Sqlite;

internal static class DailyPreparationChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool rejected=false;try{action();}catch(Exception e)when(e is InvalidDataException or InvalidOperationException or ArgumentException or JsonException or OverflowException){rejected=true;}Check(rejected,name);}
        const string owner="S-1-5-21-101-202-303-1001";var sidValue=new SecurityIdentifier(owner);byte[] sid=new byte[sidValue.BinaryLength];sidValue.GetBinaryForm(sid,0);
        DriverApplicationId App(string name)=>DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\"+name+".exe\0"));
        var app=App("fixture");DriverApplicationId Resolve(string path)=>app;
        var binding=new DriverRelayBinding(77,88,12345,0);Guid run=Guid.NewGuid(),instance=Guid.NewGuid();
        var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="original",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="192.0.2.5",Port=1080};
        var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"prepare-"+Guid.NewGuid());Directory.CreateDirectory(root);string path=Path.Combine(root,"experiment.db");
        try
        {
            var store=RoutingStore.CreateOffline(path,owner);store.WriteState(store.Read() with{State=ExperimentalRunState.Starting,RunId=run,SavedRevision=1,SavedConfiguration=config});
            var producer=new RoutePublications(run,instance);var initial=producer.Prepare(config,sid,binding,1,1,Resolve);store.PrepareStart(initial);
            var request=DailyPrepareRequest.From(initial);var receiver=new RoutePublications(run,instance);int originals=0;
            var boundary=new DailyPreparationBoundary(receiver,store,sid,binding,Resolve,()=>originals++);
            byte[] before=File.ReadAllBytes(path);var receipt=boundary.Prepare(RoutingStore.Bytes(request));
            Check(receipt.Phase=="PreparedOnly"&&receipt.PublicationId==initial.Token&&receipt.InstanceId==instance&&receipt.RunId==run&&receipt.NativeRevision==1&&receipt.SavedRevision==1,"separate worker map imports the exact original token and identities");
            Check(receipt.StageTemplateSha256==Convert.ToHexString(SHA256.HashData(initial.StageBytes))&&originals==2,"prepared receipt binds canonical Stage template and original worker checks");
            Check(before.SequenceEqual(File.ReadAllBytes(path)),"preparation performs no persistent mutation or dispatch journal write");
            Check(boundary.Prepare(RoutingStore.Bytes(request))==receipt,"identical private preparation replays same receipt without new token");
            var imported=receiver.ImportPrepared(request,sid,binding,Resolve);Check(ReferenceEquals(imported,receiver.ImportPrepared(request,sid,binding,Resolve)),"duplicate import returns same frozen candidate object");
            var context=new DailyRedirectContext(initial.Token,1,0,new RedirectedDestination(1,999,new System.Net.IPEndPoint(System.Net.IPAddress.Parse("203.0.113.7"),443)));
            Reject(()=>receiver.Resolve(run,instance,context),"prepared-only candidate is not a published/forwardable map");
            using(var frame=new MemoryStream())
            {
                await BrokerPrivateFrames.WriteAsync(frame,request);frame.Position=0;byte[] body=await WireProtocol.ReadFrameAsync(frame,CancellationToken.None);
                Check(boundary.Prepare(body)==receipt,"existing bounded private frame format carries same candidate in memory");
            }
            foreach(var invalid in new[]{request with{Schema="unknown"},request with{RunId=Guid.NewGuid()},request with{InstanceId=Guid.NewGuid()},request with{PublicationId=Guid.NewGuid()},request with{PublicationId=Guid.Empty},request with{ExpectedPublicationId=Guid.NewGuid()},request with{ExpectedNativeRevision=1},request with{NativeRevision=2},request with{SavedRevision=2},request with{OperationId=Guid.NewGuid()},request with{StageTemplate=request.StageTemplate[..^1]},request with{Configuration=config with{Upstreams=[upstream with{Port=1081}]}}})
                Reject(()=>boundary.Prepare(RoutingStore.Bytes(invalid)),"schema/run/instance/token/base/revision/saved/operation/template/config mismatch refused");
            string json=Encoding.UTF8.GetString(RoutingStore.Bytes(request));
            Reject(()=>boundary.Prepare(Encoding.UTF8.GetBytes(json[..^1]+",\"unknown\":1}")),"unknown private preparation field refused");
            Reject(()=>boundary.Prepare(Encoding.UTF8.GetBytes("{\"schema\":\"duplicate\","+json[1..])),"duplicate private field refused");
            Reject(()=>boundary.Prepare(new byte[ExperimentalProtocol.MaximumFrameBytes+1]),"oversized private preparation refused");
            Reject(()=>boundary.Prepare(new byte[]{0xFF}),"invalid UTF8 private preparation refused");
            Reject(()=>new DailyPreparationBoundary(new(run,instance),store,sid,binding with{PortV4=12346},Resolve,()=>{}).Prepare(RoutingStore.Bytes(request)),"same protected template cannot bind a different held listener");
            Reject(()=>new DailyPreparationBoundary(new(run,instance),store,sid,binding,_=>App("different"),()=>{}).Prepare(RoutingStore.Bytes(request)),"worker app ID must reconstruct identical native template");
            byte[] otherSid=sid.ToArray();otherSid[^1]^=1;
            Reject(()=>new DailyPreparationBoundary(new(run,instance),store,otherSid,binding,Resolve,()=>{}).Prepare(RoutingStore.Bytes(request)),"owner SID mismatch is caught by template reconstruction");
            Reject(()=>new DailyPreparationBoundary(new(run,instance),store,sid,binding,Resolve,()=>throw new InvalidDataException()).Prepare(RoutingStore.Bytes(request)),"original worker/listener failure refuses before importing candidate");
            var lateFailureMap=new RoutePublications(run,instance);int checks=0;
            Reject(()=>new DailyPreparationBoundary(lateFailureMap,store,sid,binding,Resolve,()=>{if(++checks==2)throw new InvalidDataException();}).Prepare(RoutingStore.Bytes(request)),"original identity lost after import returns no prepared receipt");
            Reject(()=>lateFailureMap.Resolve(run,instance,context),"late preparation failure still cannot expose the candidate to relay");
            Check(new DailyPreparationBoundary(lateFailureMap,store,sid,binding,Resolve,()=>{}).Prepare(RoutingStore.Bytes(request))==receipt,"same retained candidate can be verified again without minting another token");

            void Blob(string column,byte[] value){using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadWrite,Pooling=false}.ToString());db.Open();using var cmd=db.CreateCommand();cmd.CommandText=$"UPDATE daily_publications SET {column}=$body WHERE token=$token";cmd.Parameters.AddWithValue("$body",value);cmd.Parameters.AddWithValue("$token",initial.Token.ToString("D"));cmd.ExecuteNonQuery();}
            byte[] tampered=request.StageTemplate.ToArray();tampered[144]^=1;Blob("stage_template",tampered);
            Reject(()=>new DailyPreparationBoundary(new(run,instance),store,sid,binding,Resolve,()=>{}).Prepare(RoutingStore.Bytes(request with{StageTemplate=tampered})),"even matching stored/request bytes cannot bypass local held-listener reconstruction");Blob("stage_template",request.StageTemplate);
            Blob("ordinal_map",RoutingStore.Bytes(Array.Empty<DailyOrdinal>()));Reject(()=>boundary.Prepare(RoutingStore.Bytes(request)),"ordinal map must match enabled rule order and stable upstream references");Blob("ordinal_map",RoutingStore.Bytes(initial.Ordinals));
            var initialStage=new DriverRequest(DriverCommand.Stage,1,0,1,initial.Policy,initial.Token);store.Journal(initial.Token,initialStage,DailyDriverWire.Encode(initialStage));
            Reject(()=>boundary.Prepare(RoutingStore.Bytes(request)),"preparation replay cannot re-admit already dispatched Stage intent");
            var initialActivate=new DriverRequest(DriverCommand.Activate,2,0,1);store.Journal(initial.Token,initialActivate,DailyDriverWire.Encode(initialActivate));
            receiver.Published(imported);producer.Published(initial); // Simulated confirmation only; no transport exists.
            var active=store.Read() with{State=ExperimentalRunState.Running,ActiveConfiguration=config,ActiveSavedRevision=1,ActivePublicationId=initial.Token,NativeRevision=1};store.WriteState(active);
            var draft=config with{Upstreams=[upstream with{Port=1081}]};var candidate=producer.Prepare(draft,sid,binding,2,2,Resolve);Guid operation=Guid.NewGuid();
            var applying=active with{State=ExperimentalRunState.Unknown,SavedRevision=2,SavedConfiguration=draft,ActiveConfiguration=null,ActiveSavedRevision=null,ActivePublicationId=null,NativeRevision=null,ApplyPhase=DailyApplyPhase.Applying,ApplyOperationId=operation};
            Guid acceptedId=Guid.NewGuid();store.Commit(acceptedId,"prepare-fixture",new(){Version=new(3,0),RequestId=acceptedId,Success=true,Payload=JsonSerializer.SerializeToElement(new{},RoutingStore.Json)},applying,candidate,active);
            var next=DailyPrepareRequest.From(candidate,operation,initial.Token);byte[] acceptedBytes=File.ReadAllBytes(path);var second=boundary.Prepare(RoutingStore.Bytes(next));
            Check(second.OperationId==operation&&second.ExpectedNativeRevision==1&&second.ExpectedPublicationId==initial.Token&&second.PublicationId==candidate.Token&&second.NativeRevision==2&&second.Phase=="PreparedOnly","same worker prepares accepted next candidate with original base and operation");
            Check(File.ReadAllBytes(path).SequenceEqual(acceptedBytes)&&store.Read().ApplyPhase==DailyApplyPhase.Applying&&store.Read().ActivePublicationId is null,"next preparation leaves accepted saved state and native dispatch columns unchanged");
            Check(receiver.Resolve(run,instance,context).Upstream.Port==1080,"original published map remains independently usable after candidate preparation");
            Reject(()=>receiver.Resolve(run,instance,context with{Token=candidate.Token,Revision=2}),"next prepared token cannot route before actual publication confirmation");
            Reject(()=>boundary.Prepare(RoutingStore.Bytes(next with{OperationId=Guid.NewGuid()})),"wrong operation cannot reuse same prepared candidate");
            Reject(()=>receiver.ImportPrepared(next with{ExpectedPublicationId=Guid.NewGuid()},sid,binding,Resolve),"worker map rejects incorrect current base even with valid candidate bytes");
            Reject(()=>receiver.ImportPrepared(next with{SavedRevision=1},sid,binding,Resolve),"new native candidate cannot reuse an older saved revision");
            Reject(()=>receiver.ImportPrepared(next with{Configuration=draft with{Upstreams=[upstream with{Port=1082}]}},sid,binding,Resolve),"same Stage bytes with different user-mode upstream configuration are not an identical replay");
            receiver.Rejected(candidate); // Imported candidate is a different object; cannot discard it by producer reference.
            Check(boundary.Prepare(RoutingStore.Bytes(next))==second,"foreign candidate object cannot release original worker preparation");
            var workerCandidate=receiver.ImportPrepared(next,sid,binding,Resolve);receiver.Rejected(workerCandidate);
            Reject(()=>boundary.Prepare(RoutingStore.Bytes(next)),"rejected candidate token remains spent and cannot be reused");
            receiver.EndRun();Reject(()=>boundary.Prepare(RoutingStore.Bytes(next)),"ended original run cannot import a preparation");
            var bounded=new RoutePublications(run,instance);Guid last=Guid.Empty;
            for(ulong revision=1;revision<=21;revision++)
            {
                if(revision==10)
                {
                    var refused=new RoutePublication(run,instance,Guid.NewGuid(),revision,(long)revision,config,sid,binding,Resolve);var retry=DailyPrepareRequest.From(refused,null,last);var pending=bounded.ImportPrepared(retry,sid,binding,Resolve);
                    Check(ReferenceEquals(pending,bounded.ImportPrepared(retry,sid,binding,Resolve)),"candidate retry does not add another successful generation");bounded.Rejected(pending);
                }
                var p=new RoutePublication(run,instance,Guid.NewGuid(),revision,(long)revision,config,sid,binding,Resolve);var r=DailyPrepareRequest.From(p,null,last);var importedBounded=bounded.ImportPrepared(r,sid,binding,Resolve);bounded.Published(importedBounded);last=p.Token;
            }
            Check(last!=Guid.Empty,"one rejected import and replay still permit Start plus twenty published generations");
            var nextOverLimit=new RoutePublication(run,instance,Guid.NewGuid(),22,22,config,sid,binding,Resolve);Reject(()=>bounded.ImportPrepared(DailyPrepareRequest.From(nextOverLimit,null,last),sid,binding,Resolve),"import refuses 22nd total publication after Start plus twenty successes, before any dispatch");
            var spent=new RoutePublications(run,instance);
            for(int i=0;i<256;i++){var p=new RoutePublication(run,instance,Guid.NewGuid(),1,1,config,sid,binding,Resolve);var r=DailyPrepareRequest.From(p);var staged=spent.ImportPrepared(r,sid,binding,Resolve);if(i==255)Check(ReferenceEquals(staged,spent.ImportPrepared(r,sid,binding,Resolve)),"exact pending replay remains idempotent at token quota");spent.Rejected(staged);}
            var exhausted=new RoutePublication(run,instance,Guid.NewGuid(),1,1,config,sid,binding,Resolve);Reject(()=>spent.ImportPrepared(DailyPrepareRequest.From(exhausted),sid,binding,Resolve),"import refuses token 257 without forgetting rejected token history");
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} DAILY PREPARATION CHECKS PASSED; private frames in memory and project-local SQLite; no driver/SCM/process/socket/Stage execution.");
    }
}
