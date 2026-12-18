using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyClosedRestoreChecks
{
    private const string Owner="S-1-5-21-710-720-730-1001";
    internal static void Run()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"closed-restore-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            using(var f=new Fixture(Path.Combine(root,"success")))
            {
                bool writerDenied=false;f.BeforeRuntime=()=>{try{using var writer=new FileStream(f.SourceFile,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);}catch(IOException){writerDenied=true;}};
                var result=f.Run();var receipt=JsonSerializer.Deserialize<DailyMaintenanceConfigurationReceipt>(result.Output)!;
                Check(result.Code==0&&receipt.Schema==DailyClosedRestoreCli.Schema&&receipt.RunId==f.RunId&&receipt.OperationId==f.Operation.ToString("N")&&receipt.SavedRevision==7,"same-package bound restore returns success only after closed readback");
                Check(File.ReadAllBytes(f.SourceFile).SequenceEqual(f.Original)&&File.ReadAllBytes(f.TargetFile).SequenceEqual(f.Original),"restore copies exact original v3 bytes and preserves retained source");
                var independent=QuiescenceRuntimeReader.ReadDailyConfiguration(f.Target,Owner,f.RunId,(_,_)=>{});
                Check(independent.DatabaseSha256==f.Expected.DatabaseSha256&&independent.ConfigurationSha256==f.Expected.ConfigurationSha256&&receipt.DatabaseSha256==independent.DatabaseSha256,"new independent SQLite reader verifies database/configuration digests and saved state");
                Check(writerDenied&&f.NativeChecks==3&&!f.RuntimeHeld,"source guard survives copy and repeated strict system checks; exclusive runtime released at completion");
                var replay=f.Run();Check(replay.Code==1&&JsonDocument.Parse(replay.Output).RootElement.GetProperty("Outcome").GetString()=="RejectedBeforeMutation"&&File.ReadAllBytes(f.TargetFile).SequenceEqual(f.Original),"repeat never overwrites even an exact already-restored target");
            }
            foreach(string scenario in new[]{"operation","manifest","marker","database","configuration","revision","run","source-identity","source-run","source-unknown","disabled","runtime","missing-runtime","existing","residual","gate","post-create","final-identity"})
            {
                using var f=new Fixture(Path.Combine(root,scenario));var args=f.Args.ToArray();
                switch(scenario)
                {
                    case "operation":args[1]=Guid.NewGuid().ToString("N");break;
                    case "manifest":args[3]=new string('C',64);break;case "marker":args[4]=new string('C',64);break;
                    case "database":args[5]=new string('C',64);break;case "configuration":args[6]=new string('C',64);break;case "revision":args[7]="8";break;case "run":args[2]=Guid.NewGuid().ToString("D");break;
                    case "source-identity":f.SourceTrusted=false;break;
                    case "source-run":f.Store.WriteState(f.Saved with{RunId=Guid.NewGuid()});break;
                    case "source-unknown":f.Store.WriteState(f.Saved with{State=ExperimentalRunState.Unknown,ReasonCode="daily_stop_unverified"});break;
                    case "disabled":f.Disabled=false;break;case "runtime":f.BeforeRuntime=()=>throw new IOException();break;
                    case "missing-runtime":Directory.Delete(f.Target);break;
                    case "existing":File.WriteAllText(f.TargetFile,"do-not-overwrite");break;case "residual":File.WriteAllText(Path.Combine(f.Target,"run-unknown.json"),"retain");break;
                    case "gate":File.Delete(Path.Combine(f.Gate,"maintenance.json"));break;case "post-create":f.FailPostCreate=true;break;case "final-identity":f.ChangeIdentityAfterCreate=true;break;
                }
                byte[] sourceBefore=File.ReadAllBytes(f.SourceFile);var result=f.Run(args);using var failure=JsonDocument.Parse(result.Output);bool partial=scenario is "post-create" or "final-identity";
                Check(result.Code==1&&failure.RootElement.GetProperty("Schema").GetString()=="Winflux.Daily.ClosedRestoreFailure.v1"&&failure.RootElement.GetProperty("Outcome").GetString()==(partial?"PartialStopNoRetry":"RejectedBeforeMutation"),"identity/state/digest/lease/residual failure distinguishes before-write refusal from partial restore");
                Check(File.ReadAllBytes(f.SourceFile).SequenceEqual(sourceBefore)&&!f.RuntimeHeld&&(partial||scenario=="existing"||!File.Exists(f.TargetFile)),"failed restore never changes retained source, leaks runtime lease or invents completed target");
                if(scenario=="existing")Check(File.ReadAllText(f.TargetFile)=="do-not-overwrite","existing target bytes remain untouched");
                if(partial)Check(File.Exists(f.TargetFile)&&File.ReadAllBytes(f.TargetFile).SequenceEqual(sourceBefore),"post-create proof failure preserves target evidence without rollback/deletion");
            }
            using(var f=new Fixture(Path.Combine(root,"syntax")))
            {
                foreach(var args in new[]{f.Args[..7],[..f.Args,"path"],f.Args.Select((s,i)=>i==1?Guid.Empty.ToString("N"):s).ToArray(),f.Args.Select((s,i)=>i==7?"-1":s).ToArray()})
                {int entries=f.Entries;var result=f.Run(args);Check(result.Code==2&&result.Output==""&&f.Entries==entries,"invalid syntax/extra paths/empty operation/revision reject before protected environment");}
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} CLOSED RESTORE CHECKS PASSED; real project-local copy/flush/SQLite/gate guards, substituted install/SCM/runtime lease; no SYSTEM/device/network execution.");
    }
    private sealed class Fixture:IDailyClosedRestoreEnvironment,IDisposable
    {
        internal readonly Guid Operation=Guid.NewGuid(),RunId=Guid.NewGuid();internal readonly string Gate,Source,Target,SourceFile,TargetFile;internal readonly DailyStore Store;internal readonly DailyRoutingState Saved;internal readonly DailyClosedConfigurationReadback Expected;internal readonly byte[] Original;internal readonly string[] Args;
        private readonly DailyMigrationIdentity identity=new(Owner,BrokerInstallation.ExpectedRoot,new string('B',64),new string('A',64));private DailyStartupAdmission? admission;
        internal bool Disabled=true,SourceTrusted=true,RuntimeHeld,FailPostCreate,ChangeIdentityAfterCreate;internal Action? BeforeRuntime;internal int NativeChecks,Entries;
        internal Fixture(string root)
        {
            Gate=Path.Combine(root,"gate");Source=Path.Combine(root,"held","runtime");Target=Path.Combine(root,"installed","runtime");foreach(string path in new[]{Gate,Source,Target})Directory.CreateDirectory(path);
            File.WriteAllBytes(Path.Combine(Gate,"registration.lock"),[]);File.WriteAllText(Path.Combine(Gate,"maintenance.json"),JsonSerializer.Serialize(new{Schema="Winflux.Daily.V3MaintenanceAdmission.v1",State="Maintenance",OperationId=Operation.ToString("N"),Machine="<V3-TEST-HOST>",OwnerSid=Owner,identity.ManifestSha256,identity.InstallMarkerSha256,RecordedUtc=DateTime.UtcNow.ToString("o")}));
            SourceFile=Path.Combine(Source,"experiment.db");TargetFile=Path.Combine(Target,"experiment.db");Store=DailyStore.CreateOffline(SourceFile,Owner);Guid proxy=Guid.NewGuid();
            var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[new(){Id=proxy,Name="A",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="192.0.2.5",Port=1080}],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=proxy}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
            Saved=Store.Read() with{RunId=RunId,State=ExperimentalRunState.Stopped,SavedRevision=7,SavedConfiguration=config,ReasonCode="daily_stopped"};Store.WriteState(Saved);Original=File.ReadAllBytes(SourceFile);Expected=QuiescenceRuntimeReader.ReadDailyConfiguration(Source,Owner,RunId,(_,_)=>{});
            Args=[DailyClosedRestoreCli.Mode,Operation.ToString("N"),RunId.ToString("D"),identity.ManifestSha256,identity.InstallMarkerSha256,Expected.DatabaseSha256,Expected.ConfigurationSha256,"7"];
        }
        internal (int Code,string Output) Run(string[]? args=null){using var output=new StringWriter();int code=DailyClosedRestoreCli.Run(args??Args,this,output,new StringWriter());return(code,output.ToString());}
        public IDisposable EnterRegistration(){Entries++;return admission=DailyStartupAdmission.Open(Gate,(_,_)=>{},true);}
        public DailyMigrationIdentity VerifyInstallation()=>ChangeIdentityAfterCreate&&File.Exists(TargetFile)?identity with{InstallMarkerSha256=new string('C',64)}:identity;
        public void VerifyMaintenance(Guid operation,DailyMigrationIdentity id)=>admission!.VerifyMaintenance(operation,id,"<V3-TEST-HOST>");
        public void VerifyDisabled(DailyMigrationIdentity id){if(!Disabled)throw new InvalidDataException();try{using var contender=new FileStream(Path.Combine(Gate,"registration.lock"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);throw new Exception("Lock missing");}catch(IOException){NativeChecks++;}}
        public DailyClosedRestorePaths VerifySource(Guid operation,DailyMigrationIdentity id){if(!SourceTrusted)throw new InvalidDataException();return new(Source,Target);}
        public IDisposable EnterRuntimeExclusive(){BeforeRuntime?.Invoke();RuntimeHeld=true;return new RuntimeLease(()=>RuntimeHeld=false);}
        public void VerifyPath(string path,bool directory){if(FailPostCreate&&path==TargetFile&&File.Exists(path))throw new UnauthorizedAccessException();}
        public void Dispose()=>admission?.Dispose();
    }
    private sealed class RuntimeLease(Action release):IDisposable{public void Dispose()=>release();}
}
