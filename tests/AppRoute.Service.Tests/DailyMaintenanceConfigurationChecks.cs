using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyMaintenanceConfigurationChecks
{
    private const string Owner="S-1-5-21-710-720-730-1001";
    internal static void Run()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"maintenance-read-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            var env=new EnvironmentFake(root);var args=new[]{DailyMaintenanceConfigurationCli.Mode,env.Operation.ToString("N"),env.Run.ToString("D")};
            (int Code,string Output) Run(string[]? supplied=null){using var output=new StringWriter();int code=DailyMaintenanceConfigurationCli.Run(supplied??args,env,output,new StringWriter());return(code,output.ToString());}
            byte[] before=File.ReadAllBytes(env.Database);var success=Run();
            var receipt=JsonSerializer.Deserialize<DailyMaintenanceConfigurationReceipt>(success.Output)!;
            Check(success.Code==0&&receipt.Schema==DailyMaintenanceConfigurationCli.Schema&&receipt.OperationId==env.Operation.ToString("N")&&receipt.RunId==env.Run&&receipt.SavedRevision==7&&receipt.OwnerSid==Owner,"exact maintenance CLI returns bounded same-operation/run/owner configuration receipt");
            Check(receipt.ManifestSha256==env.Identity.ManifestSha256&&receipt.InstallMarkerSha256==env.Identity.InstallMarkerSha256&&receipt.DatabaseSha256==env.Read(env.Run).DatabaseSha256&&receipt.ConfigurationSha256==env.Read(env.Run).ConfigurationSha256,"receipt binds installed manifest/marker and actual closed database/configuration digests");
            Check(File.ReadAllBytes(env.Database).SequenceEqual(before)&&success.Output.Length<4096&&!success.Output.Contains("192.0.2.5",StringComparison.Ordinal)&&!success.Output.Contains("Executable",StringComparison.Ordinal),"one-shot receipt contains no config/path body and makes no database writes");
            Check(env.HeldChecks==4,"same registration lock remains held through both maintenance and Disabled checks");
            foreach(var bad in new[]{new[]{args[0]},new[]{args[0],Guid.Empty.ToString("N"),args[2]},new[]{args[0],env.Operation.ToString("D"),args[2]},new[]{args[0],args[1],Guid.Empty.ToString("D")},new[]{args[0],args[1]," "+args[2]},new[]{args[0],args[1],args[2],"arbitrary-path"}})
            {int entries=env.Entries;var result=Run(bad);Check(result.Code==2&&result.Output==""&&env.Entries==entries,"invalid N/D/empty/extra-path arguments refuse before protected environment access");}
            var baseState=env.State();
            foreach(var state in new[]{baseState with{OperationId=Guid.NewGuid().ToString("N")},baseState with{ManifestSha256=new string('C',64)},baseState with{InstallMarkerSha256=new string('D',64)},baseState with{OwnerSid="S-1-5-21-9-9-9-1001"},baseState with{Machine="Other"},baseState with{State="Inactive"},baseState with{RecordedUtc="unknown"}})
            {env.Write(state);var result=Run();Check(result.Code==1&&result.Output=="","maintenance operation/manifest/marker/owner/machine/state/time mismatch never emits success");}
            env.Write(baseState);File.WriteAllText(env.StatePath,"{broken");Check(Run().Code==1&&Run().Output=="","corrupt maintenance JSON remains refused and is not repaired");env.Write(baseState);
            env.Disabled=false;var disabled=Run();Check(disabled.Code==1&&disabled.Output=="","non-Disabled/Stopped system boundary cannot emit readback");env.Disabled=true;
            File.Delete(env.StatePath);var absent=Run();Check(absent.Code==1&&absent.Output=="","readback requires an effective maintenance marker and never initializes it");env.Write(baseState);
            env.Store.WriteState(env.Saved with{RunId=Guid.NewGuid()});var wrongRun=Run();Check(wrongRun.Code==1&&wrongRun.Output=="","closed database of another stopped run is rejected");
            env.Store.WriteState(env.Saved with{State=ExperimentalRunState.Unknown,ReasonCode="daily_stop_unverified"});var unknown=Run();Check(unknown.Code==1&&unknown.Output=="","unknown product stop cannot become maintenance success");env.Store.WriteState(env.Saved);
            env.ChangeIdentity=true;env.InstallReads=0;var changed=Run();Check(changed.Code==1&&changed.Output=="","changed installed identity at final verification yields no receipt");env.ChangeIdentity=false;env.InstallReads=0;
            env.DriftDisabled=true;env.DisabledReads=0;var drift=Run();Check(drift.Code==1&&drift.Output=="","final independent Disabled/database proof must still match the exact readback");env.DriftDisabled=false;
            using(var held=DailyStartupAdmission.Open(env.GateRoot,(_,_)=>{},true)){var locked=Run();Check(locked.Code==1&&locked.Output=="","parent-held registration lock refuses child readback instead of bypassing or waiting");}
            foreach(var phase in Enum.GetValues<DailyMaintenanceReadbackPhase>())
            {
                env.FailPhase=phase;env.InstallReads=0;byte[] database=File.ReadAllBytes(env.Database);using var output=new StringWriter();using var error=new StringWriter();
                int code=DailyMaintenanceConfigurationCli.Run(args,env,output,error);string diagnostic=error.ToString();
                Check(code==1&&output.ToString()==""&&diagnostic.Contains("Phase="+phase+";",StringComparison.Ordinal)&&diagnostic.Length<200&&!diagnostic.Contains("SECRET",StringComparison.Ordinal),"every failure stage emits only its fixed bounded stderr label and no success JSON");
                using var released=new FileStream(Path.Combine(env.GateRoot,"registration.lock"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                Check(File.ReadAllBytes(env.Database).SequenceEqual(database),"stage diagnostic does not mutate database or retain registration exclusion");
            }
            env.FailPhase=null;env.InstallReads=0;
            Check(Run().Code==0,"valid protected flow remains reusable without clearing maintenance state");
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} MAINTENANCE CONFIGURATION CHECKS PASSED; local gate/SQLite/reader, substitute install/SCM boundary; no fixed installation/SYSTEM/SCM/device/network execution.");
    }
    private sealed record StateDocument(string Schema,string State,string OperationId,string Machine,string OwnerSid,string ManifestSha256,string InstallMarkerSha256,string RecordedUtc);
    private sealed class EnvironmentFake:IDailyMaintenanceConfigurationEnvironment
    {
        internal readonly Guid Operation=Guid.NewGuid(),Run=Guid.NewGuid();internal readonly string GateRoot,Database,StatePath;internal readonly DailyStore Store;internal readonly DailyRoutingState Saved;
        internal readonly DailyMigrationIdentity Identity=new(Owner,BrokerInstallation.ExpectedRoot,new string('B',64),new string('A',64));
        internal bool Disabled=true,ChangeIdentity,DriftDisabled;internal int Entries,HeldChecks,InstallReads,DisabledReads;internal DailyMaintenanceReadbackPhase? FailPhase;private DailyStartupAdmission? admission;
        internal EnvironmentFake(string root)
        {
            GateRoot=Path.Combine(root,"gate");Directory.CreateDirectory(GateRoot);File.WriteAllBytes(Path.Combine(GateRoot,"registration.lock"),[]);StatePath=Path.Combine(GateRoot,"maintenance.json");Write(State());
            string runtime=Path.Combine(root,"runtime");Directory.CreateDirectory(runtime);Database=Path.Combine(runtime,"experiment.db");Store=DailyStore.CreateOffline(Database,Owner);Guid proxy=Guid.NewGuid();
            var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[new(){Id=proxy,Name="A",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="192.0.2.5",Port=1080}],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=proxy}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
            Saved=Store.Read() with{RunId=Run,State=ExperimentalRunState.Stopped,SavedRevision=7,SavedConfiguration=config,ReasonCode="daily_stopped"};Store.WriteState(Saved);
        }
        internal StateDocument State()=>new("Winflux.Daily.V3MaintenanceAdmission.v1","Maintenance",Operation.ToString("N"),"<V3-TEST-HOST>",Owner,Identity.ManifestSha256,Identity.InstallMarkerSha256,DateTime.UtcNow.ToString("o"));
        internal void Write(StateDocument state)=>File.WriteAllText(StatePath,JsonSerializer.Serialize(state));
        private void Fail(DailyMaintenanceReadbackPhase phase){if(FailPhase==phase)throw new UnauthorizedAccessException("SECRET path/username/exception text");}
        public IDisposable EnterRegistration(){Fail(DailyMaintenanceReadbackPhase.Registration);Entries++;return admission=DailyStartupAdmission.Open(GateRoot,(_,_)=>{},true);}
        public DailyMigrationIdentity VerifyInstallation(){InstallReads++;Fail(InstallReads>1?DailyMaintenanceReadbackPhase.Revalidate:DailyMaintenanceReadbackPhase.InstalledIdentity);return ChangeIdentity&&InstallReads>1?Identity with{InstallMarkerSha256=new string('C',64)}:Identity;}
        private void Held(){try{using var contender=new FileStream(Path.Combine(GateRoot,"registration.lock"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);throw new Exception("Lock not held");}catch(IOException){HeldChecks++;}}
        public void VerifyMaintenance(Guid op,DailyMigrationIdentity identity){Fail(DailyMaintenanceReadbackPhase.MaintenanceIdentity);Held();admission!.VerifyMaintenance(op,identity,"<V3-TEST-HOST>");}
        public string VerifyDisabled(DailyMigrationIdentity identity){Fail(DailyMaintenanceReadbackPhase.Disabled);Held();if(!Disabled)throw new InvalidDataException();DisabledReads++;return DriftDisabled&&DisabledReads>1?new string('E',64):QuiescenceRuntimeReader.Read(Path.GetDirectoryName(Database)!,Owner,(_,_)=>{},daily:true).Files.Single().Sha256;}
        public DailyClosedConfigurationReadback Read(Guid run){Fail(DailyMaintenanceReadbackPhase.Read);return QuiescenceRuntimeReader.ReadDailyConfiguration(Path.GetDirectoryName(Database)!,Owner,run,(_,_)=>{});}
    }
}
