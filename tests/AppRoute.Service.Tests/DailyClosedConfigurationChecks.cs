using System.Security.Cryptography;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyClosedConfigurationChecks
{
    internal static void Run()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool refused=false;try{action();}catch(Exception e)when(e is InvalidDataException or UnauthorizedAccessException or JsonException){refused=true;}Check(refused,name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"closed-config-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            const string owner="S-1-5-21-101-202-303-1001";Guid run=Guid.NewGuid(),upstream=Guid.NewGuid();
            string path=Path.Combine(root,"experiment.db");var store=DailyStore.CreateOffline(path,owner);
            var configuration=new DailyConfiguration{SchemaVersion=3,Upstreams=[new(){Id=upstream,Name="已保存代理 A",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="192.0.2.5",Port=1080}],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
            var stopped=store.Read() with{State=ExperimentalRunState.Stopped,RunId=run,SavedRevision=9,SavedConfiguration=configuration,ReasonCode="daily_stopped"};store.WriteState(stopped);
            byte[] before=File.ReadAllBytes(path);int directoryChecks=0;bool writerDenied=false;
            var result=QuiescenceRuntimeReader.ReadDailyConfiguration(root,owner,run,(p,directory)=>
            {
                if(directory&&++directoryChecks==2)
                {try{using var writer=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);}catch(IOException){writerDenied=true;}}
            });
            Check(result.RunId==run&&result.SavedRevision==9&&result.ConfigurationSha256==Convert.ToHexString(SHA256.HashData(DailyStore.Bytes(configuration))),"matching confirmed Stopped run returns exact saved revision and DailyStore canonical configuration digest");
            Check(result.DatabaseSha256==Convert.ToHexString(SHA256.HashData(before))&&File.ReadAllBytes(path).SequenceEqual(before)&&Directory.GetFiles(root).Length==1,"readback hashes unchanged closed database without sidecars, initialization or migration");
            Check(writerDenied&&directoryChecks==2,"original file guard excludes a concurrent writer through final protected-path revalidation");
            using(var released=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))Check(released.Length==before.Length,"all readonly SQLite and guard handles are released before caller restore/move work");
            string output=JsonSerializer.Serialize(result);Check(!output.Contains(configuration.Upstreams[0].Ipv4,StringComparison.Ordinal)&&!output.Contains("Apps",StringComparison.Ordinal)&&!output.Contains(configuration.Upstreams[0].Name,StringComparison.Ordinal),"fixed readback contains no endpoint, executable path or saved configuration body");
            Reject(()=>QuiescenceRuntimeReader.ReadDailyConfiguration(root,owner,Guid.NewGuid(),(_,_)=>{}),"different stopped RunId cannot attest the original public Stop");
            int emptyChecks=0;Reject(()=>QuiescenceRuntimeReader.ReadDailyConfiguration(root,owner,Guid.Empty,(_,_)=>emptyChecks++),"empty confirmed run rejected before filesystem access");Check(emptyChecks==0,"invalid run never invokes path trust seam");
            Reject(()=>QuiescenceRuntimeReader.ReadDailyConfiguration(root,"S-1-5-21-9-9-9-1001",run,(_,_)=>{}),"original SQLite owner mismatch is refused");
            Reject(()=>QuiescenceRuntimeReader.ReadDailyConfiguration(root,owner,run,(_,_)=>throw new UnauthorizedAccessException()),"unverified filesystem protection cannot yield a configuration readback");
            foreach(var state in new[]{stopped with{State=ExperimentalRunState.Idle},stopped with{State=ExperimentalRunState.Unknown,ReasonCode="daily_stop_unverified"},stopped with{RunId=null},stopped with{ReasonCode="daily_migrated_offline"},stopped with{SavedRevision=0,SavedConfiguration=null}})
            {
                store.WriteState(state);byte[] current=File.ReadAllBytes(path);
                Reject(()=>QuiescenceRuntimeReader.ReadDailyConfiguration(root,owner,run,(_,_)=>{}),"Idle/Unknown/missing run/non-normal stop/empty configuration cannot satisfy confirmed closed configuration");
                Check(File.ReadAllBytes(path).SequenceEqual(current),"refused state is never rewritten into Stopped or migrated");
            }
            store.WriteState(stopped with{State=ExperimentalRunState.Idle});Check(QuiescenceRuntimeReader.Read(root,owner,(_,_)=>{},daily:true).PersistedState=="Idle","existing general quiescence reader retains its Idle compatibility");
            store.WriteState(stopped);string sidecar=path+"-wal";File.WriteAllText(sidecar,"");
            Reject(()=>QuiescenceRuntimeReader.ReadDailyConfiguration(root,owner,run,(_,_)=>{}),"retained sidecar rejects readback before opening SQLite");File.Delete(sidecar);
            var repeated=QuiescenceRuntimeReader.ReadDailyConfiguration(root,owner,run,(_,_)=>{});
            Check(repeated==QuiescenceRuntimeReader.ReadDailyConfiguration(root,owner,run,(_,_)=>{})&&repeated.ConfigurationSha256==result.ConfigurationSha256&&repeated.SavedRevision==result.SavedRevision&&repeated.DatabaseSha256==Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))),"repeated readback stays stable and hashes the current file after fixture state writes");
            string legacy=Path.Combine(root,"legacy");Directory.CreateDirectory(legacy);string legacyPath=Path.Combine(legacy,"experiment.db");var old=new ExperimentalBrokerStore(legacyPath);old.BindOwner(owner);byte[] legacyBytes=File.ReadAllBytes(legacyPath);
            Reject(()=>QuiescenceRuntimeReader.ReadDailyConfiguration(legacy,owner,run,(_,_)=>{}),"schema2 database is refused without implicit migration");Check(File.ReadAllBytes(legacyPath).SequenceEqual(legacyBytes),"schema mismatch leaves original legacy database bytes unchanged");
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} CLOSED CONFIGURATION CHECKS PASSED; project-local SQLite and file guards only; no SYSTEM/SCM/device/network or production caller execution.");
    }
}
