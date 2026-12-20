using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyRecoveryMigrationChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool condition,string name){if(!condition)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool refused=false;try{action();}catch{refused=true;}Check(refused,name);}
        const string owner="S-1-5-21-101-202-303-1001";
        var old=new ExperimentalConfiguration{SchemaVersion=2,Proxy=new(){Kind=ExperimentalProxyKind.HttpConnect,Ipv4="192.0.2.4",Port=7890},Rules=[new(){Executable=@"C:\Apps\a.exe",Action=ExperimentalAction.Proxy},new(){Executable=@"C:\Apps\b.exe",Action=ExperimentalAction.Direct}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch"));string root=Path.Combine(scratch,"daily-recovery-"+Guid.NewGuid());Directory.CreateDirectory(root);
        string MakeLegacy(string name){string folder=Path.Combine(root,name);Directory.CreateDirectory(folder);string file=Path.Combine(folder,"experiment.db");var legacy=new BrokerStoreV2(file);legacy.BindOwner(owner);legacy.SaveState(new(){State=ExperimentalRunState.Stopped,SavedRevision=7,SavedConfiguration=old});return file;}
        try
        {
            bool Compatible(uint firstShare,uint secondShare)=>(firstShare&4)!=0&&(secondShare&4)!=0;
            Check(Compatible(InstallationMaintenanceLease.Share(false),InstallationMaintenanceLease.Share(false))&&!Compatible(InstallationMaintenanceLease.Share(false),InstallationMaintenanceLease.Share(true))&&!Compatible(InstallationMaintenanceLease.Share(true),InstallationMaintenanceLease.Share(false)),"directory DELETE-share model permits broker/worker readers and symmetrically rejects maintenance/start overlap");
            foreach(var args in new[]{new[]{DailyMigrationCli.Mode},new[]{DailyMigrationCli.Mode,Guid.Empty.ToString("D"),Path.Combine(root,"backup.db")},new[]{DailyMigrationCli.Mode,Guid.NewGuid().ToString("B"),Path.Combine(root,"backup.db")},new[]{DailyMigrationCli.Mode,Guid.NewGuid().ToString("D"),"relative.db"}})
            {using var output=new StringWriter();var env=new EnvironmentFake(MakeLegacy("invalid-"+passed),owner);Check(DailyMigrationCli.Run(args,env,output,new StringWriter())==2&&output.ToString()==""&&env.InstallReads==0,"invalid migration syntax refuses before protected environment/native boundary");}
            string path=MakeLegacy("success"),backup=Path.Combine(root,"original.backup");byte[] original=File.ReadAllBytes(path);var environment=new EnvironmentFake(path,owner);
            (int Exit,string Output) Run(EnvironmentFake e,Guid? request=null,string? backupPath=null){using var output=new StringWriter();int code=DailyMigrationCli.Run([DailyMigrationCli.Mode,(request??Guid.NewGuid()).ToString("D"),backupPath??backup],e,output,new StringWriter());return(code,output.ToString());}
            Check(DailyMigrationCli.ApprovedNative12Sha256=="D9926B568D0C856C4F61C13063841D4C52B277D56E659925BF4600BA1A9352A4","migration pin equals independently verified D59 formal test-signed candidate digest");
            string unsignedPath=MakeLegacy("unsigned-pin"),unsignedBackup=Path.Combine(root,"unsigned.backup");byte[] unsignedBefore=File.ReadAllBytes(unsignedPath);
            var unsignedEnvironment=new EnvironmentFake(unsignedPath,owner){CandidateSha256="DD48B3A75026028F36E041A2A5B611C70A55A8BBA1A2AD60D40A8984D1AFA756"};
            var unsigned=Run(unsignedEnvironment,backupPath:unsignedBackup);
            Check(unsigned.Exit==1&&unsigned.Output==""&&!File.Exists(unsignedBackup)&&File.ReadAllBytes(unsignedPath).SequenceEqual(unsignedBefore)&&DailyMigrationCli.ReadMajor(unsignedPath)==2&&!unsignedEnvironment.StartRefusedWhileHeld,"old unsigned digest explicitly refused before migration lease/backup with exact schema2 bytes unchanged");
            unsignedEnvironment.CandidateSha256="4EDA2F10DD153D68309604745EDEEE2C9818C742140E63C5C1AFC1EDE57F1400";var oldSigned=Run(unsignedEnvironment,backupPath:unsignedBackup);
            Check(oldSigned.Exit==1&&oldSigned.Output==""&&!File.Exists(unsignedBackup)&&File.ReadAllBytes(unsignedPath).SequenceEqual(unsignedBefore)&&DailyMigrationCli.ReadMajor(unsignedPath)==2,"previous signed digest is no longer approved and leaves old database bytes unchanged");
            Guid id=Guid.NewGuid();var result=Run(environment,id);
            Check(result.Exit==0,"explicit offline v3-SCM/v2-data window completes migration with fake OS evidence");
            using var document=JsonDocument.Parse(result.Output);var receipt=document.RootElement.Deserialize<DailyMigrationReceipt>(ExperimentalQuiescence.Json)!;
            Check(document.RootElement.EnumerateObject().Count()==9&&receipt.Schema==DailyMigrationCli.Schema&&receipt.RequestId==id&&receipt.OwnerSid==owner&&receipt.InstallRoot==BrokerInstallation.ExpectedRoot&&receipt.SavedRevision==7,"bounded PascalCase migration receipt has exact nine fields and request/owner/revision binding");
            Check(File.ReadAllBytes(backup).SequenceEqual(original)&&receipt.SourceDatabaseSha256==DailyMigration.FileHash(backup)&&receipt.DatabaseSha256==DailyMigration.FileHash(path),"receipt hashes bind exact old backup and closed new database");
            Check(environment.SawV2&&environment.SawV3&&environment.StartRefusedWhileHeld&&!environment.Held&&environment.WorkerMutexAbsent,"migration holds separate lease while independently requiring absent worker mutex and mixed SCM/data proof");
            var migrated=new RoutingStore(path,owner).Read();var converted=migrated.SavedConfiguration!;
            Check(converted.Upstreams[0].Kind==old.Proxy.Kind&&converted.Upstreams[0].Ipv4==old.Proxy.Ipv4&&converted.Upstreams[0].Port==old.Proxy.Port&&converted.Rules.Select(r=>r.Action).SequenceEqual(old.Rules.Select(r=>r.Action))&&converted.Rules[0].UpstreamId==converted.Upstreams[0].Id&&converted.Rules[1].UpstreamId is null,"real local SQLite conversion preserves saved endpoint/actions/order/stable references");
            Guid repeatId=Guid.NewGuid();var repeat=Run(environment,repeatId);
            Check(repeat.Exit==0&&JsonSerializer.Deserialize<DailyMigrationReceipt>(repeat.Output,ExperimentalQuiescence.Json) is{} again&&again.RequestId==repeatId&&again.DatabaseSha256==receipt.DatabaseSha256&&RoutingStore.Bytes(new RoutingStore(path,owner).Read()).SequenceEqual(RoutingStore.Bytes(migrated)),"completed rerun verifies original backup and candidate identity without changing database or IDs");
            environment.Manifest=new string('C',64);var changedManifest=Run(environment);Check(changedManifest.Exit==1&&changedManifest.Output=="","completed rerun refuses different candidate manifest identity");environment.Manifest=new string('B',64);
            byte[] backupBytes=File.ReadAllBytes(backup);File.WriteAllText(backup,"different backup");var badBackup=Run(environment);Check(badBackup.Exit==1&&badBackup.Output=="","completed rerun refuses mismatched backup without success receipt");File.WriteAllBytes(backup,backupBytes);

            foreach(string failure in new[]{"scm_mode","broker_start","driver_start","broker_running","driver_running","worker_mutex","process","device","wfp","manifest","driver_pin","path"})
            {
                string candidate=MakeLegacy("refuse-"+failure);byte[] before=File.ReadAllBytes(candidate);var denied=new EnvironmentFake(candidate,owner){Failure=failure};string deniedBackup=Path.Combine(root,failure+".backup");var refused=Run(denied,backupPath:deniedBackup);
                Check(refused.Exit==1&&refused.Output==""&&File.ReadAllBytes(candidate).SequenceEqual(before),"offline migration refuses "+failure+" while preserving original source bytes");
            }
            string atomic=MakeLegacy("atomic"),atomicBackup=Path.Combine(root,"atomic.backup");byte[] atomicBefore=File.ReadAllBytes(atomic);
            Reject(()=>DailyMigration.Migrate(atomic,atomicBackup,owner,()=>{},(_,_)=>{},environment.Identity,()=>throw new IOException("fake failure before commit")),"failure inside write transaction rolls back entire schema/identity transition");
            Check(File.ReadAllBytes(atomic).SequenceEqual(atomicBefore)&&File.ReadAllBytes(atomicBackup).SequenceEqual(atomicBefore)&&DailyMigration.ReadLegacy(atomic,owner).SavedRevision==7,"failed transaction keeps original database bytes and exact recoverable backup");
            DailyMigration.Migrate(atomic,atomicBackup,owner,()=>{},(_,_)=>{},environment.Identity);
            Check(RoutingStore.Bytes(new RoutingStore(atomic,owner).Read().SavedConfiguration).SequenceEqual(RoutingStore.Bytes(converted)),"retrying identical restored source produces same deterministic IDs");
            string guarded=MakeLegacy("backup-guard"),guardBackup=Path.Combine(root,"guard.backup");
            DailyMigration.Migrate(guarded,guardBackup,owner,()=>{},(_,_)=>{},environment.Identity,()=>Reject(()=>File.WriteAllText(guardBackup,"overwrite"),"original backup stays nonwritable while schema transaction is in flight"));
            Check(DailyMigrationCli.ReadMajor(guarded)==3&&DailyMigrationCli.ReadMajor(guardBackup)==2,"guarded original backup remains readable schema2 after commit");
            string changed=MakeLegacy("changed-source"),changedBackup=Path.Combine(root,"changed.backup");int proofs=0;
            Reject(()=>DailyMigration.Migrate(changed,changedBackup,owner,()=>{if(++proofs==2){var writer=new BrokerStoreV2(changed);writer.SaveState(writer.Read() with{SavedRevision=8});}},(_,_)=>{},environment.Identity),"source hash change after backup refuses before schema transaction mutation");
            Check(DailyMigrationCli.ReadMajor(changed)==2&&DailyMigration.ReadLegacy(changed,owner).SavedRevision==8&&DailyMigration.ReadLegacy(changedBackup,owner).SavedRevision==7,"concurrent source edit is not overwritten and original backup remains recoverable");
            string post=MakeLegacy("post-commit");var postEnv=new EnvironmentFake(post,owner){FailAfterCommit=true};string postBackup=Path.Combine(root,"post.backup");var unknown=Run(postEnv,backupPath:postBackup);
            Check(unknown.Exit==1&&unknown.Output==""&&DailyMigrationCli.ReadMajor(post)==3&&DailyMigrationCli.ReadMajor(postBackup)==2,"post-commit proof failure yields unknown/no receipt while original backup remains recoverable");
            postEnv.FailAfterCommit=false;Check(Run(postEnv,backupPath:postBackup).Exit==0,"repeated explicit call can verify completed migration after lost final proof");
            string wrongOwnerPath=MakeLegacy("owner");byte[] ownerBefore=File.ReadAllBytes(wrongOwnerPath);var wrongOwner=Run(new EnvironmentFake(wrongOwnerPath,"S-1-5-21-9-9-9-1001"),backupPath:Path.Combine(root,"owner.backup"));Check(wrongOwner.Exit==1&&wrongOwner.Output==""&&File.ReadAllBytes(wrongOwnerPath).SequenceEqual(ownerBefore),"migration never rebinds missing/different original SQLite owner");
            string unbound=MakeLegacy("unbound"),unboundBackup=Path.Combine(root,"unbound.backup");DailyMigration.Migrate(unbound,unboundBackup,owner,()=>{},(_,_)=>{});
            var unboundResult=Run(new EnvironmentFake(unbound,owner),backupPath:unboundBackup);Check(unboundResult.Exit==1&&unboundResult.Output=="","older foundation migration without candidate identity cannot be silently adopted by protected CLI");

            var configuration=converted;
            async Task RecoveryCase(string name,bool cleanupResult,bool loadFails=false,bool launchAttempt=false,bool throwCleanup=false,bool slowLoad=false)
            {
                string folder=Path.Combine(root,"recover-"+name);Directory.CreateDirectory(folder);var store=RoutingStore.CreateOffline(Path.Combine(folder,"experiment.db"),owner);store.WriteState(store.Read() with{SavedRevision=7,SavedConfiguration=configuration});
                var life=new RecoveryLifecycle{Result=cleanupResult,LoadFails=loadFails,ThrowCleanup=throwCleanup};if(slowLoad)life.LoadGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
                bool launchCalled=false;
                var runtime=new WorkerRoutingRuntime(life,(_,_,_)=>{launchCalled=true;throw new IOException("launch outcome unproven");},_=>{},()=>{},()=>launchAttempt?new(55,66):throw new IOException("known before-launch preparation failure"));
                var broker=new RoutingBroker(owner,store,runtime);
                byte[] Request(string operation,object payload)=>RoutingStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=Guid.NewGuid(),Operation=operation,Payload=JsonSerializer.SerializeToElement(payload,RoutingStore.Json)});
                Check(broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=7,DurationSeconds=null}),owner).Success,name+": accepted start persists before original load");
                Task originalStartup=broker.Pending;
                await life.LoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
                if(slowLoad)
                {
                    Check(broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=store.Read().RunId}),owner).Success,name+": Stop latches while original load remains pending");
                    Check(life.Cleanups==0&&!broker.Pending.IsCompleted&&store.Read().State!=ExperimentalRunState.Stopped,name+": observation/Stop cannot cancel original load or guess cleanup");life.LoadGate!.SetResult();
                }
                await originalStartup.WaitAsync(TimeSpan.FromSeconds(4));
                if(!loadFails&&!launchAttempt)
                {
                    await life.CleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
                    Check(!runtime.Completion.IsCompleted&&store.Read().State!=ExperimentalRunState.Stopped&&life.Cleanups==1,name+": original pre-worker cleanup stays pending with no false Stopped");
                    Check(!broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=7,DurationSeconds=null}),owner).Success,name+": no replacement run while independent cleanup is pending");
                    life.CleanupGate.SetResult();await runtime.Completion.WaitAsync(TimeSpan.FromSeconds(4));
                }
                await broker.Pending.WaitAsync(TimeSpan.FromSeconds(4));
                using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(4));while(store.Read().State is ExperimentalRunState.Starting||cleanupResult&&!loadFails&&!launchAttempt&&store.Read().State!=ExperimentalRunState.Stopped)await Task.Delay(10,limit.Token);
                Check(store.Read().State==(cleanupResult&&!loadFails&&!launchAttempt?ExperimentalRunState.Stopped:ExperimentalRunState.Unknown)&&store.Read().SavedRevision==7,name+": only proven cleanup writes Stopped and saved configuration remains");
                Check(launchCalled==launchAttempt&&life.Cleanups==(!loadFails&&!launchAttempt?1:0),name+": no worker/native replacement or cleanup after unknown launch/load");
            }
            await RecoveryCase("known-pre-worker",true);
            await RecoveryCase("residual-unproven",false);
            await RecoveryCase("cleanup-error",false,throwCleanup:true);
            await RecoveryCase("load-error",false,loadFails:true);
            await RecoveryCase("launch-error",false,launchAttempt:true);
            await RecoveryCase("late-load-stop",true,slowLoad:true);
        }
        finally
        {
            string absolute=Path.GetFullPath(root);if(!absolute.StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(absolute,true);
        }
        Console.WriteLine($"ALL {passed} DAILY RECOVERY/MIGRATION CHECKS PASSED; project-local SQLite and fake protected/SCM/process/native boundaries; no installed migration or native/service execution.");
    }
    private sealed class EnvironmentFake(string path,string owner):IDailyMigrationEnvironment
    {
        internal int InstallReads;internal bool Held,SawV2,SawV3,StartRefusedWhileHeld,FailAfterCommit;internal string Failure="",Manifest=new('B',64);internal bool WorkerMutexAbsent=true;
        internal string CandidateSha256="D9926B568D0C856C4F61C13063841D4C52B277D56E659925BF4600BA1A9352A4";
        internal DailyMigrationIdentity Identity=>new(owner,BrokerInstallation.ExpectedRoot,new string('A',64),Manifest);
        private string Database=>path;
        public DailyMigrationInstallation VerifyInstallation(){InstallReads++;if(Failure=="manifest")throw new InvalidDataException();return new(Identity,path,Failure=="driver_pin"?new string('0',64):CandidateSha256);}
        public IDisposable EnterExclusive(){if(Held)throw new IOException();Held=true;try{EnterStart();}catch(IOException){StartRefusedWhileHeld=true;}return new Lease(()=>Held=false);}
        private void EnterStart(){if(Held)throw new IOException("fake sharing violation");}
        public void VerifyPath(string _,bool directory){if(Failure=="path")throw new UnauthorizedAccessException();}
        public void VerifyOffline(bool schema3)
        {
            if(!Held)throw new InvalidOperationException();SawV2|=!schema3;SawV3|=schema3;
            if(FailAfterCommit&&schema3)throw new IOException("fake lost final proof");
            ExperimentalQuiescence.Observe(Guid.NewGuid(),new Probe(this,schema3));
        }
        private sealed class Lease(Action dispose):IDisposable{public void Dispose()=>dispose();}
        private sealed class Probe(EnvironmentFake env,bool schema3):IQuiescenceProbe
        {
            public QuiescenceInstallation VerifyInstallationReadOnly(){var id=env.Identity;string root=id.InstallRoot;return new(id.OwnerSid,root,Path.Combine(root,"AppRoute.Service.exe"),Path.Combine(root,"driver","AppRoute.sys"),@"Global\AppRoute.Experimental.Worker."+id.OwnerSid,id.InstallMarkerSha256,id.ManifestSha256);}
            public QuiescenceNativeEvidence ObserveNative(QuiescenceInstallation install)
            {
                string image=$"\"{install.Image}\" {DailyModes.Service} \"{Path.Combine(install.InstallRoot,"owner-config.json")}\"";
                BrokerWindowsServices.ValidateConfiguration(16,env.Failure=="broker_start"?3u:4u,env.Failure=="scm_mode"?"old-mode":image,"LocalSystem",16,image,"LocalSystem",4);
                BrokerWindowsServices.ValidateConfiguration(1,env.Failure=="driver_start"?3u:4u,install.DriverImage,null,1,install.DriverImage,expectedStartType:4);
                return new(env.Failure=="broker_running"?4u:1u,env.Failure=="driver_running"?4u:1u,true,true,env.Failure=="process",false,env.WorkerMutexAbsent&&env.Failure!="worker_mutex",env.Failure=="device"?0:2,env.Failure=="wfp"?0:ExperimentalQuiescence.ProviderNotFound,ExperimentalQuiescence.SublayerNotFound,Enumerable.Repeat(ExperimentalQuiescence.CalloutNotFound,4).ToArray());
            }
            public QuiescenceRuntimeEvidence ObserveRuntimeReadOnly(QuiescenceInstallation install)=>QuiescenceRuntimeReader.Read(Path.GetDirectoryName(env.Database)!,install.OwnerSid,(_,_)=>{},daily:schema3);
        }
    }
    private sealed class RecoveryLifecycle:IBrokerRuntime
    {
        internal bool Result,LoadFails,ThrowCleanup;internal int Cleanups;internal TaskCompletionSource? LoadGate;
        internal TaskCompletionSource LoadEntered=new(TaskCreationOptions.RunContinuationsAsynchronously),CleanupEntered=new(TaskCreationOptions.RunContinuationsAsynchronously),CleanupGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> HasUnknownExistingObjectsAsync()=>Task.FromResult(false);
        public async Task LoadFreshDriverAsync(){LoadEntered.SetResult();if(LoadGate is not null)await LoadGate.Task;if(LoadFails)throw new IOException("fake original load failure");}
        public async Task<bool> CleanupBeforeWorkerAsync(Guid run,long saved){Cleanups++;CleanupEntered.SetResult();await CleanupGate.Task;if(ThrowCleanup)throw new IOException("fake residual proof error");return Result;}
        public Task UnloadOwnedDriverAsync()=>throw new Exception("must use bounded pre-worker proof");
        public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start,Action<BrokerWorkerObservation> observe,CancellationToken stop)=>throw new Exception("must use daily worker delegate");
    }
}
