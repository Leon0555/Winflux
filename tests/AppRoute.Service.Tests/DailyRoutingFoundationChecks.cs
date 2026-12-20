using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;
using Microsoft.Data.Sqlite;

internal static class DailyRoutingFoundationChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed=0;void Check(bool v,string n){if(!v)throw new Exception("FAILED: "+n);Interlocked.Increment(ref passed);Console.WriteLine("PASS "+n);}
        void Reject(Action a,string n){bool rejected=false;try{a();}catch(Exception e)when(e is InvalidDataException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or SqliteException or JsonException){rejected=true;}Check(rejected,n);}
        const string owner="S-1-5-21-101-202-303-1001";var sidValue=new SecurityIdentifier(owner);byte[] sid=new byte[sidValue.BinaryLength];sidValue.GetBinaryForm(sid,0);
        var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));DriverApplicationId Resolve(string path)=>app;
        var relay=new DriverRelayBinding(17,123,12345,0);Guid run=Guid.NewGuid(),instance=Guid.NewGuid();
        var ack=new ExperimentalAcknowledgments{UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true};
        Guid a=Guid.NewGuid(),b=Guid.NewGuid();
        DailyConfiguration Config(int ap=1080,int bp=1081)=>new(){SchemaVersion=3,Acknowledge=ack,Upstreams=[new(){Id=a,Name="A",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="127.0.0.1",Port=ap},new(){Id=b,Name="B",Kind=ExperimentalProxyKind.Socks5,Ipv4="127.0.0.1",Port=bp}],Rules=[new(){Id=Guid.Parse("11111111-1111-4111-8111-111111111111"),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=a},new(){Id=Guid.Parse("22222222-2222-4222-8222-222222222222"),Executable=@"C:\Apps\b.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=b},new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\direct.exe",Enabled=true,Action=ExperimentalAction.Direct,UpstreamId=null},new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\disabled.exe",Enabled=false,Action=ExperimentalAction.Block,UpstreamId=null}]};
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch"));string root=Path.Combine(scratch,"daily-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            var old=new ExperimentalConfiguration{SchemaVersion=2,Proxy=new(){Kind=ExperimentalProxyKind.HttpConnect,Ipv4="192.0.2.4",Port=7890},Rules=[new(){Executable=@"C:\Apps\a.exe",Action=ExperimentalAction.Proxy},new(){Executable=@"C:\Apps\b.exe",Action=ExperimentalAction.Direct},new(){Executable=@"C:\Apps\c.exe",Action=ExperimentalAction.Block}],Acknowledge=ack};
            string source=Path.Combine(root,"legacy.db"),backup=Path.Combine(root,"legacy.backup");var legacy=new BrokerStoreV2(source);legacy.BindOwner(owner);legacy.SaveState(new(){State=ExperimentalRunState.Stopped,SavedRevision=7,SavedConfiguration=old});byte[] original=File.ReadAllBytes(source);
            Reject(()=>new RoutingStore(source,owner),"v3 store refuses schema2 without implicit initialization");
            var migrated=DailyMigration.Migrate(source,backup,owner,()=>{},(_,_)=>{});var migratedState=migrated.Read();var converted=migratedState.SavedConfiguration!;
            Check(File.ReadAllBytes(backup).SequenceEqual(original)&&migratedState.SavedRevision==7&&migratedState.State==ExperimentalRunState.Stopped,"offline migration preserves exact backup and saved revision");
            Check(converted.Upstreams is[{Kind:ExperimentalProxyKind.HttpConnect,Ipv4:"192.0.2.4",Port:7890}]&&converted.Rules.Select(r=>r.Action).SequenceEqual(old.Rules.Select(r=>r.Action))&&converted.Rules.Select(r=>r.Executable).SequenceEqual(old.Rules.Select(r=>r.Executable))&&converted.Acknowledge==ack,"migration preserves endpoint/protocol/rule order/actions/acknowledgments");
            Check(converted.Rules[0].UpstreamId==converted.Upstreams[0].Id&&converted.Rules.Skip(1).All(r=>r.UpstreamId is null)&&converted.Rules.All(r=>r.Enabled&&r.Id!=Guid.Empty),"migration installs stable references only on original Proxy rules");
            Check(RoutingStore.Bytes(DailyMigration.Migrate(source,backup,owner,()=>throw new Exception("completed migration must not rerun native proof"),(_,_)=>{}).Read()).SequenceEqual(RoutingStore.Bytes(migratedState)),"rerun completed migration never generates new IDs or reinterprets v3");
            string restored=Path.Combine(root,"restored.db");File.WriteAllBytes(restored,original);var restoredDaily=DailyMigration.Migrate(restored,Path.Combine(root,"restored.backup"),owner,()=>{},(_,_)=>{});
            Check(RoutingStore.Bytes(restoredDaily.Read().SavedConfiguration).SequenceEqual(RoutingStore.Bytes(converted)),"restoring original backup and rerunning deterministically produces same stable IDs");
            Reject(()=>new BrokerStoreV2(source).Read(),"old v2 reader refuses migrated database");
            Reject(()=>new RoutingStore(source,"S-1-5-21-9-9-9-1001"),"v3 owner binding is not rebound");
            string bad=Path.Combine(root,"unknown.db");var unknown=new BrokerStoreV2(bad);unknown.BindOwner(owner);unknown.SaveState(new(){State=ExperimentalRunState.Unknown,SavedRevision=7,SavedConfiguration=old});byte[] badBefore=File.ReadAllBytes(bad);
            Reject(()=>DailyMigration.Migrate(bad,Path.Combine(root,"unknown.backup"),owner,()=>{},(_,_)=>{}),"unconfirmed legacy state cannot migrate");Check(File.ReadAllBytes(bad).SequenceEqual(badBefore),"refused migration leaves source bytes intact");
            string conflict=Path.Combine(root,"conflict.db");File.WriteAllBytes(conflict,original);string conflictBackup=Path.Combine(root,"conflict.backup");File.WriteAllText(conflictBackup,"different original");
            Reject(()=>DailyMigration.Migrate(conflict,conflictBackup,owner,()=>{},(_,_)=>{}),"different existing backup cannot be overwritten");Check(File.ReadAllBytes(conflict).SequenceEqual(original),"backup conflict cannot mutate source");

            Guid token=Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");var policy=new ExperimentalDriverPolicy(sid,[new(DriverRuleAction.Proxy,app)],relay);var request=new DriverRequest(DriverCommand.Stage,9,7,8,policy,token);
            byte[] stage=DailyDriverWire.Encode(request);Check(stage.Length==33192&&U16(stage,6)==2&&U32(stage,8)==33192&&Convert.ToHexString(stage.AsSpan(33176))=="00112233445566778899AABBCCDDEEFF","ABI1.2 Stage exact size/minor/RFC4122 token offset");
            byte[] prefix=stage.AsSpan(0,33176).ToArray();BinaryPrimitives.WriteUInt16LittleEndian(prefix.AsSpan(6),1);BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(8),33176);
            Check(prefix.SequenceEqual(ExperimentalDriverWire.Encode(request with{PublicationId=Guid.Empty})),"ABI1.2 preserves original policy bytes and zero padding");
            Reject(()=>ExperimentalDriverWire.Encode(request),"ABI1.1 never silently drops publication token");Reject(()=>DailyDriverWire.Encode(request with{PublicationId=Guid.Empty}),"ABI1.2 Stage requires nonzero token");
            var query=new DriverRequest(DriverCommand.Query,1);byte[] good=Reply(DailyDriverWire.Encode(query),0,7,token,8,Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f"),ExperimentalDriverState.Staged);
            Check(DailyDriverWire.Decode(good,query) is{Revision:7,StagedRevision:8,Capabilities:7,State:ExperimentalDriverState.Staged},"ABI1.2 accepts simultaneous active/staged identities under exact capability mask");
            foreach(var malformed in new[]{good[..72],[..good,(byte)0],Change(good,6,1),Change(good,56,3),Change(good,56,15),Change(good,60,1),Change(good,40,1),Change(good,44,1),Change(good,72,0xFF)})
            {
                if(malformed.Length==104&&malformed[72]==0xFF){var value=DailyDriverWire.Decode(malformed,query);Check(value.ActivePublicationId!=token,"token bytes remain identity-sensitive rather than ignored");}
                else Reject(()=>DailyDriverWire.Decode(malformed,query),"ABI1.2 rejects old/unknown size/version/capability/reserved values");
            }
            byte[] zeroActive=good.ToArray();zeroActive.AsSpan(72,16).Clear();Reject(()=>DailyDriverWire.Decode(zeroActive,query),"nonzero native revision requires nonzero active token");
            byte[] zeroStaged=good.ToArray();zeroStaged.AsSpan(88,16).Clear();Reject(()=>DailyDriverWire.Decode(zeroStaged,query),"nonzero staged revision requires nonzero staged token");
            var maps=new RoutePublications(run,instance);var config=Config();var publication=maps.Prepare(config,sid,relay,1,1,Resolve);maps.Published(publication);
            var context=Context(publication,0);var parsed=RoutePublications.ParseContext(context);
            Check(maps.Resolve(run,instance,parsed).Upstream.Id==a&&maps.Resolve(run,instance,RoutePublications.ParseContext(Context(publication,1))).Upstream.Id==b,"same run/token/revision plus native ordinal selects distinct stable upstreams");
            foreach(var invalid in new[]{context[..48],[..context,(byte)0],Change(context,68,1),Change(context,4,2),Change(context,28,1)})Reject(()=>RoutePublications.ParseContext(invalid),"redirect context exact72/version/reserved/IPv4 strict");
            Reject(()=>maps.Resolve(Guid.NewGuid(),instance,parsed),"wrong run rejected");Reject(()=>maps.Resolve(run,Guid.NewGuid(),parsed),"wrong driver-instance mapping rejected");Reject(()=>maps.Resolve(run,instance,parsed with{Token=Guid.NewGuid()}),"unknown token rejected");Reject(()=>maps.Resolve(run,instance,parsed with{Revision=2}),"mismatched native revision rejected");Reject(()=>maps.Resolve(run,instance,parsed with{Ordinal=2}),"Direct ordinal cannot be relayed");Reject(()=>maps.Resolve(run,instance,parsed with{Ordinal=3}),"disabled/out-of-range ordinal rejected");
            var changed=config with{Rules=config.Rules.Select((r,i)=>i==0?r with{UpstreamId=b}:r).ToArray()};var next=maps.Prepare(changed,sid,relay,2,2,Resolve);maps.Published(next);
            Check(maps.Resolve(run,instance,parsed).Upstream.Id==a&&maps.Resolve(run,instance,RoutePublications.ParseContext(Context(next,0))).Upstream.Id==b,"old delayed context keeps frozen A while new publication chooses B");
            var edited=changed with{Upstreams=changed.Upstreams.Select(p=>p.Id==b?p with{Port=12346}:p).ToArray()};var third=maps.Prepare(edited,sid,relay,3,3,Resolve);maps.Published(third);
            Check(maps.Resolve(run,instance,RoutePublications.ParseContext(Context(next,0))).Upstream.Port==1081&&maps.Resolve(run,instance,RoutePublications.ParseContext(Context(third,0))).Upstream.Port==12346,"referenced endpoint edit only changes the new immutable generation");
            var filtered=config with{Rules=config.Rules.Select((r,i)=>i==0?r with{Enabled=false}:r).ToArray()};var filteredMaps=new RoutePublications(run,instance);var filteredPublication=filteredMaps.Prepare(filtered,sid,relay,1,1,Resolve);filteredMaps.Published(filteredPublication);
            Check(filteredPublication.Policy.Rules.Count==2&&filteredMaps.Resolve(run,instance,RoutePublications.ParseContext(Context(filteredPublication,0))).RuleId==config.Rules[1].Id,"native ordinals are assigned after enabled filtering and retain stable rule identity");
            var directOnly=config with{Rules=[config.Rules[2]]};var directPublication=new RoutePublications(run,instance).Prepare(directOnly,sid,relay,1,1,Resolve);
            Check(directPublication.Policy.Relay is null&&directPublication.StageBytes.AsSpan(128,24).SequenceEqual(new byte[24]),"Direct/Block-only nonempty publication preserves absent native relay binding");
            using(var wrongVersion=new DailyDriverSession(new NativeFixture(1,publication.Token){Minor=1}))Reject(()=>wrongVersion.Query(),"first Query refuses ABI1.1 without fallback");
            var stoppedDriver=new NativeFixture(1,publication.Token){StateOverride=ExperimentalDriverState.Stopped};using(var stoppedSession=new DailyDriverSession(stoppedDriver))Reject(()=>stoppedSession.Publish(next,1,publication.Token,()=>{}),"retained matching tokens in Stopped state never authorize publication");
            Check(!stoppedDriver.Commands.Contains(DriverCommand.Stage),"stopped native state rejected before Stage");
            var returned=publication.Configuration;((IList<DailyRule>)returned.Rules)[0]=returned.Rules[0] with{UpstreamId=b};Check(publication.Resolve(0).Upstream.Id==a,"configuration getter cannot mutate a published map");
            var bounded=new RoutePublications(Guid.NewGuid(),Guid.NewGuid());for(ulong i=1;i<=21;i++){var p=bounded.Prepare(config,sid,relay,(long)i,i,Resolve);bounded.Published(p);}Reject(()=>bounded.Prepare(config,sid,relay,22,22,Resolve),"22nd total generation refused before Stage after Start plus twenty successful Applies");Reject(()=>new RoutePublications(run,instance).Prepare(config with{Rules=[]},sid,null,1,1,Resolve),"empty enabled native policy explicitly refused");

            byte[] Request(string op,object payload,Guid? id=null,int version=3)=>RoutingStore.Bytes(new ExperimentalRequest{Version=new(version,0),RequestId=id??Guid.NewGuid(),Operation=op,Payload=JsonSerializer.SerializeToElement(payload,RoutingStore.Json)});
            DailyRoutingState Running(RoutePublication p)=>new(){State=ExperimentalRunState.Running,SavedRevision=1,SavedConfiguration=p.Configuration,RunId=p.RunId,ActiveSavedRevision=1,NativeRevision=1,ActivePublicationId=p.Token,ActiveConfiguration=p.Configuration,ApplyPhase=DailyApplyPhase.None};
            var stoppedStore=RoutingStore.CreateOffline(Path.Combine(root,"save.db"),owner);var stoppedBroker=new RoutingBroker(owner,stoppedStore);byte[] save=Request("save",new DailySavePayload(0,config));
            Check(stoppedBroker.Handle(save,owner).Success&&stoppedStore.Read().SavedRevision==1,"v3 strict Save persists stable IDs/revision without native claims");Check(stoppedBroker.Handle(save,owner).Success&&stoppedStore.Read().SavedRevision==1,"v3 Save replay is persistent and idempotent");Check(stoppedBroker.Handle(save,"S-1-5-18").Error?.Code=="unauthorized","actual authenticated nonowner cannot read/replay/mutate");Check(stoppedBroker.Handle(Request("get_state",new{},version:2),owner).Error?.Code=="unsupported_version","v2 messages cannot select v3 behavior");Check(stoppedBroker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),owner).Error?.Code=="unavailable","unlinked native worker cannot report a real Start");
            var store=RoutingStore.CreateOffline(Path.Combine(root,"apply.db"),owner);var activeMaps=new RoutePublications(run,instance);var active=activeMaps.Prepare(config,sid,relay,1,1,Resolve);activeMaps.Published(active);store.WriteState(Running(active));var driver=new NativeFixture(1,active.Token);int journalChecks=0;
            driver.OnMutation=bytes=>{using var db=ReadDb(Path.Combine(root,"apply.db"));using var cmd=db.CreateCommand();string column=(DriverCommand)U32(bytes,12)==DriverCommand.Stage?"stage_request":"activate_request";cmd.CommandText=$"SELECT {column} FROM daily_publications ORDER BY rowid DESC LIMIT 1";Check(((byte[])cmd.ExecuteScalar()!).SequenceEqual(bytes),"exact original native request journal precedes dispatch");journalChecks++;};
            using(var runtime=new PublicationRuntimeFixture(activeMaps,driver,store,owner,relay,Resolve,()=>true))
            {
                var broker=new RoutingBroker(owner,store,runtime,attachedToOriginalRun:true);var apply=new DailyApplyPayload{RunId=run,ExpectedSavedRevision=1,ExpectedActiveSavedRevision=1,ExpectedPublicationId=active.Token,Configuration=changed};byte[] bytes=Request("apply",apply);var response=broker.Handle(bytes,owner);Check(response.Success,"fake boundary Apply accepted/save is separate from publication");var accepted=response.Payload!.Value.Deserialize<DailyApplyAccepted>(RoutingStore.Json)!;
                await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));var state=store.Read();Check(state.SavedRevision==2&&state.ApplyOperationId==accepted.OperationId&&state.State==ExperimentalRunState.Unknown&&state.ApplyPhase==DailyApplyPhase.Unknown&&state.ActivePublicationId is null&&state.ReasonCode=="daily_fake_native_only","fake Query/Stage/Activate/Query never becomes externally Running/Confirmed");
                Check(driver.Commands.SequenceEqual(new[]{DriverCommand.Query,DriverCommand.Stage,DriverCommand.Query,DriverCommand.Activate,DriverCommand.Query})&&journalChecks==2,"same-run publication reuses low-level serialized engine and exact durable requests");Check(broker.Handle(bytes,owner).Success&&driver.Commands.Count==5,"Apply replay never dispatches second publication");Check(broker.Handle(Request("apply",apply with{ExpectedSavedRevision=2},RoutingStore.Parse<ExperimentalRequest>(bytes).RequestId),owner).Error?.Code=="request_id_conflict","same request ID with other payload conflicts");
                using(var db=ReadDb(Path.Combine(root,"apply.db"))){using var cmd=db.CreateCommand();cmd.CommandText="SELECT ordinal_map FROM daily_publications";var ordinalMap=RoutingStore.Parse<DailyOrdinal[]>((byte[])cmd.ExecuteScalar()!);Check(ordinalMap.Length==3&&ordinalMap[0].RuleId==changed.Rules[0].Id&&ordinalMap[0].UpstreamId==b,"exact filtered ordinal/stable-rule/upstream mapping is durably stored");}
                var restarted=new RoutingBroker(owner,store);Check(restarted.Handle(bytes,owner).Success&&store.Read().State==ExperimentalRunState.Unknown,"restart preserves accepted operation but never replays or restores a fake active map");
            }
            // Definite Stage refusal: only full old-token/revision/no-staged Query may reject.
            var rejectStore=RoutingStore.CreateOffline(Path.Combine(root,"reject.db"),owner);var rejectMaps=new RoutePublications(run,instance);var prior=rejectMaps.Prepare(config,sid,relay,1,1,Resolve);rejectMaps.Published(prior);rejectStore.WriteState(Running(prior));var refusing=new NativeFixture(1,prior.Token){RefuseStage=true};
            using(var runtime=new PublicationRuntimeFixture(rejectMaps,refusing,rejectStore,owner,relay,Resolve,()=>true)){var broker=new RoutingBroker(owner,rejectStore,runtime,true);var payload=new DailyApplyPayload{RunId=run,ExpectedSavedRevision=1,ExpectedActiveSavedRevision=1,ExpectedPublicationId=prior.Token,Configuration=changed};Check(broker.Handle(Request("apply",payload with{ExpectedPublicationId=Guid.NewGuid()}),owner).Error?.Code=="revision_conflict"&&rejectStore.Read().SavedRevision==1,"conflict rejected before save/native dispatch");Check(broker.Handle(Request("apply",payload),owner).Success,"definite native refusal still follows accepted/save semantics");await broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));Check(rejectStore.Read() is{State:ExperimentalRunState.Unknown,ApplyPhase:DailyApplyPhase.Unknown,SavedRevision:2,ActivePublicationId:null}&&rejectMaps.Resolve(run,instance,new(prior.Token,1,0,new(1,999,new(System.Net.IPAddress.Loopback,443)))).Upstream.Id==a,"publication-only refusal preserves frozen old map and saved draft but cannot restore active without worker health");}
            var pendingStore=RoutingStore.CreateOffline(Path.Combine(root,"pending.db"),owner);var pendingMaps=new RoutePublications(run,instance);var originalMap=pendingMaps.Prepare(config,sid,relay,1,1,Resolve);pendingMaps.Published(originalMap);pendingStore.WriteState(Running(originalMap));using var stageGate=new ManualResetEventSlim();var pendingDriver=new NativeFixture(1,originalMap.Token){StageGate=stageGate};
            using(var runtime=new PublicationRuntimeFixture(pendingMaps,pendingDriver,pendingStore,owner,relay,Resolve,()=>true))
            {
                var broker=new RoutingBroker(owner,pendingStore,runtime,true);byte[] apply=Request("apply",new DailyApplyPayload{RunId=run,ExpectedSavedRevision=1,ExpectedActiveSavedRevision=1,ExpectedPublicationId=originalMap.Token,Configuration=changed});
                Check(broker.Handle(apply,owner).Success,"Apply accepted before controlled original fake native step completes");await pendingDriver.StageEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(pendingStore.Read() is{State:ExperimentalRunState.Unknown,ApplyPhase:DailyApplyPhase.Applying,SavedRevision:2,ActivePublicationId:null},"in-flight Apply makes no old/new active claim");
                Check(broker.Handle(apply,owner).Success&&pendingDriver.Commands.Count(c=>c==DriverCommand.Stage)==1,"in-flight replay returns same acceptance without redispatch");
                Check(broker.Handle(Request("save",new DailySavePayload(2,config)),owner).Error?.Code=="run_conflict","Save cannot race an in-flight Apply");
                Check(broker.Handle(Request("apply",new DailyApplyPayload{RunId=run,ExpectedSavedRevision=2,ExpectedActiveSavedRevision=1,ExpectedPublicationId=originalMap.Token,Configuration=config}),owner).Error?.Code=="run_conflict","second Apply cannot overlap original publication");
                Check(broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=run}),owner).Success,"Stop accepts same run while retaining original fake Stage");Task stopped=broker.Pending;
                Check(!stopped.IsCompleted,"Stop does not falsely cancel/complete pending original native work");stageGate.Set();await stopped.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!pendingDriver.Commands.Contains(DriverCommand.Activate)&&pendingStore.Read() is{State:ExperimentalRunState.Unknown,ReasonCode:"daily_stop_unverified"},"Stop priority prevents not-yet-dispatched Activate and never fakes verified cleanup");
            }
            var invalidState=Running(active) with{ActivePublicationId=null};Reject(()=>RoutingStore.ValidateState(invalidState),"partial active state identity rejected");
            Reject(()=>RoutingStore.Parse<DailyRoutingState>(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(RoutingStore.Bytes(Running(active))).Replace("\"applyPhase\":\"None\"","\"applyPhase\":0"))),"daily state numeric enums rejected");
            await CheckLoopback(Config,sid,relay,Resolve,Check);
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();foreach(var file in Directory.GetFiles(root))File.Delete(file);Directory.Delete(root);}
        Console.WriteLine($"ALL {passed} DAILY ROUTING FOUNDATION CHECKS PASSED; project-local SQLite, byte/fake native fixtures and loopback TCP; no driver/WFP interception.");return passed;
    }
    private static uint U32(byte[] b,int n)=>BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(n));private static ulong U64(byte[] b,int n)=>BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(n));private static ushort U16(byte[] b,int n)=>BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(n));
    private static byte[] Change(byte[] bytes,int n,byte value){var copy=bytes.ToArray();copy[n]=value;return copy;}
    private static SqliteConnection ReadDb(string path){var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());db.Open();return db;}
    private static byte[] Reply(byte[] request,uint status,ulong active,Guid token,ulong staged,Guid stagedToken,ExperimentalDriverState state)
    {byte[] bytes=new byte[104];request.AsSpan(0,48).CopyTo(bytes);BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8),104);BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32),active);bytes.AsSpan(40,8).Clear();BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(48),status);BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(52),(uint)state);BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56),7);BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(64),staged);Convert.FromHexString(token.ToString("N")).CopyTo(bytes,72);Convert.FromHexString(stagedToken.ToString("N")).CopyTo(bytes,88);return bytes;}
    private static byte[] Context(RoutePublication p,uint ordinal)
    {byte[] b=new byte[72];BinaryPrimitives.WriteUInt32LittleEndian(b,0x31525241);BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4),1);BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6),72);BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8),p.NativeRevision);BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16),12345);BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(24),2);BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(26),443);new byte[]{203,0,113,7}.CopyTo(b,32);Convert.FromHexString(p.Token.ToString("N")).CopyTo(b,48);BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(64),ordinal);return b;}
    private sealed class NativeFixture(ulong active,Guid token):IExperimentalDriverTransport
    {
        private ulong staged;private Guid stagedToken;internal bool RefuseStage;internal ushort Minor=2;internal ExperimentalDriverState? StateOverride;internal Action<byte[]>? OnMutation;internal List<DriverCommand> Commands=[];internal ManualResetEventSlim? StageGate;internal TaskCompletionSource StageEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DriverTransportResult Exchange(byte[] request){var command=(DriverCommand)U32(request,12);Commands.Add(command);uint status=0;if(command==DriverCommand.Stage){StageEntered.TrySetResult();StageGate?.Wait();OnMutation?.Invoke(request);if(RefuseStage)status=0xC000000D;else{staged=U64(request,32);stagedToken=Guid.ParseExact(Convert.ToHexString(request.AsSpan(33176,16)),"N");}}if(command==DriverCommand.Activate){OnMutation?.Invoke(request);active=staged;token=stagedToken;staged=0;stagedToken=Guid.Empty;}byte[] result=Reply(request,status,active,token,staged,stagedToken,StateOverride??(staged!=0?ExperimentalDriverState.Staged:ExperimentalDriverState.Experimental));BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6),Minor);return new(true,0,result,104);}
        public void Dispose(){}
    }
    private static async Task CheckLoopback(Func<int,int,DailyConfiguration> configuration,byte[] sid,DriverRelayBinding relay,Func<string,DriverApplicationId> resolve,Action<bool,string> check)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(15));var ct=limit.Token;
        using var upstreamA=new TcpListener(IPAddress.Loopback,0);using var upstreamB=new TcpListener(IPAddress.Loopback,0);upstreamA.Start();upstreamB.Start();
        int Port(TcpListener listener)=>((IPEndPoint)listener.LocalEndpoint).Port;
        Guid run=Guid.NewGuid(),instance=Guid.NewGuid();var config=configuration(Port(upstreamA),Port(upstreamB));var maps=new RoutePublications(run,instance);var old=maps.Prepare(config,sid,relay,1,1,resolve);maps.Published(old);
        async Task<byte[]> Read(Stream input,int length){byte[] value=new byte[length];await input.ReadExactlyAsync(value,ct);return value;}
        async Task Server(TcpListener listener,bool socks,byte marker,bool refuse=false)
        {
            using var socket=await listener.AcceptSocketAsync(ct);using var stream=new NetworkStream(socket,false);
            if(socks){check((await Read(stream,3)).SequenceEqual(new byte[]{5,1,0}),"daily SOCKS route uses original no-auth connector");await stream.WriteAsync(new byte[]{5,0},ct);check((await Read(stream,10)).SequenceEqual(new byte[]{5,1,0,1,203,0,113,7,1,187}),"daily SOCKS destination comes from pinned context");await stream.WriteAsync(new byte[]{5,0,0,1,127,0,0,1,0,1},ct);}
            else{var header=new List<byte>();while(header.Count<1024){header.Add((await Read(stream,1))[0]);if(header.Count>=4&&Encoding.ASCII.GetString(header.ToArray()).EndsWith("\r\n\r\n",StringComparison.Ordinal))break;}check(Encoding.ASCII.GetString(header.ToArray())=="CONNECT 203.0.113.7:443 HTTP/1.1\r\nHost: 203.0.113.7:443\r\n\r\n","daily HTTP route reuses exact CONNECT handshake");await stream.WriteAsync(Encoding.ASCII.GetBytes(refuse?"HTTP/1.1 503 Unavailable\r\n\r\n":"HTTP/1.1 200 OK\r\n\r\n"),ct);if(refuse)return;}
            await stream.WriteAsync(new[]{marker},ct);byte[] value=await Read(stream,1);await stream.WriteAsync(new[]{marker,value[0]},ct);socket.Shutdown(SocketShutdown.Send);
        }
        async Task<(Socket Client,Task Relay)> Start(RoutePublication publication,uint ordinal)
        {
            using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();var client=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint,ct);var accepted=await listener.AcceptSocketAsync(ct);
            return(client,new RoutingTcpRelay(maps,run,instance,new RedirectIo(Context(publication,ordinal))).RelayAsync(accepted,ct));
        }
        // Keep A's established tunnel alive while another full immutable publication becomes current.
        Task aServer=Server(upstreamA,false,(byte)'A'),bServer=Server(upstreamB,true,(byte)'B');var a=await Start(old,0);var b=await Start(old,1);
        using(a.Client)using(b.Client)
        {
            check((await a.Client.ReceiveAsync(new byte[1],SocketFlags.Peek,ct))==1,"A established before publication change");
            byte[] aMarker=new byte[1],bMarker=new byte[1];await a.Client.ReceiveAsync(aMarker,SocketFlags.None,ct);await b.Client.ReceiveAsync(bMarker,SocketFlags.None,ct);check(aMarker[0]=='A'&&bMarker[0]=='B',"two same-run application ordinals reach distinct HTTP/SOCKS loopback upstreams concurrently");
            var nextConfig=config with{Rules=config.Rules.Select((r,i)=>i==0?r with{UpstreamId=config.Upstreams[1].Id}:r).ToArray()};var next=maps.Prepare(nextConfig,sid,relay,2,2,resolve);maps.Published(next);
            using var aStream=new NetworkStream(a.Client,false);using var bStream=new NetworkStream(b.Client,false);
            await a.Client.SendAsync(new byte[]{42},ct);await b.Client.SendAsync(new byte[]{43},ct);a.Client.Shutdown(SocketShutdown.Send);b.Client.Shutdown(SocketShutdown.Send);
            check((await Read(aStream,2)).SequenceEqual(new byte[]{(byte)'A',42})&&(await Read(bStream,2)).SequenceEqual(new byte[]{(byte)'B',43}),"normal map publication does not cancel established old A/B sockets");
            await Task.WhenAll(aServer,bServer,a.Relay,b.Relay).WaitAsync(ct);
            Task lateServer=Server(upstreamA,false,(byte)'A'),newServer=Server(upstreamB,true,(byte)'B');var late=await Start(old,0);var fresh=await Start(next,0);
            foreach(var item in new[]{(Pair:late,Marker:(byte)'A'),(Pair:fresh,Marker:(byte)'B')})
            {using(item.Pair.Client){using var stream=new NetworkStream(item.Pair.Client,false);await item.Pair.Client.SendAsync(new byte[]{7},ct);item.Pair.Client.Shutdown(SocketShutdown.Send);check((await Read(stream,3)).SequenceEqual(new[]{item.Marker,item.Marker,(byte)7}),"late old context and new context keep their own complete upstream snapshot");}}
            await Task.WhenAll(lateServer,newServer,late.Relay,fresh.Relay).WaitAsync(ct);
        }
        Task refusal=Server(upstreamA,false,0,true);var failed=await Start(old,0);bool refused=false;using(failed.Client){try{await failed.Relay;}catch(IOException){refused=true;}}await refusal;
        check(refused&&!upstreamB.Pending(),"configured A rejection closes only A connection with no B fallback");
        Task healthy=Server(upstreamB,true,(byte)'B');var usable=await Start(old,1);using(usable.Client){using var stream=new NetworkStream(usable.Client,false);await usable.Client.SendAsync(new byte[]{9},ct);usable.Client.Shutdown(SocketShutdown.Send);check((await Read(stream,3)).SequenceEqual(new byte[]{(byte)'B',(byte)'B',9}),"B remains independently usable after A rejects a connection");await Task.WhenAll(healthy,usable.Relay).WaitAsync(ct);}
    }
    private sealed class RedirectIo(byte[] context):IRedirectSocketIo
    {
        public int Query(Socket socket,int code,byte[] output){byte[] value=code==WfpRedirectMetadata.QueryContext?context:new byte[]{1,2,3};value.CopyTo(output,0);return value.Length;}
        public int Set(Socket socket,int code,byte[] input){if(code!=WfpRedirectMetadata.SetRecords||socket.Connected||!input.SequenceEqual(new byte[]{1,2,3}))throw new InvalidDataException();return 0;}
    }
}
