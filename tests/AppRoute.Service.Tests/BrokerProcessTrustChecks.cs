using System.ComponentModel;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class BrokerProcessTrustChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed=0;
        void Check(bool value,string name) { if(!value)throw new Exception("FAILED: "+name); passed++; Console.WriteLine("PASS "+name); }
        const string image=@"C:\Program Files\WinfluxExperimental\AppRoute.Service.exe";
        var calls=new List<string>();
        Check(BrokerProcessTrust.IsFixedSystemProcess(image,()=>{calls.Add("image");return image;},()=>{calls.Add("token");return "S-1-5-18";},()=>{calls.Add("alive");return true;}) && calls.SequenceEqual(new[]{"alive","image","token","alive"}),"trust requires live original object, exact full image, SYSTEM primary token and final liveness");
        Check(BrokerProcessTrust.IsFixedSystemProcess(image,()=>image.ToUpperInvariant(),()=>"S-1-5-18",()=>true),"Windows path case comparison unchanged");
        foreach(string wrong in new[]{@"C:\Other\AppRoute.Service.exe",image+".other","AppRoute.Service.exe",@"\device\harddiskvolume3\AppRoute.Service.exe"})
        {
            int tokenReads=0;
            Check(!BrokerProcessTrust.IsFixedSystemProcess(image,()=>wrong,()=>{tokenReads++;return "S-1-5-18";},()=>true) && tokenReads==0,"different full image cannot pass or fall back to module/PID lookup");
        }
        foreach(string? sid in new string?[]{null,"S-1-5-32-544","S-1-5-21-1-2-3-1001","s-1-5-18"})
            Check(!BrokerProcessTrust.IsFixedSystemProcess(image,()=>image,()=>sid,()=>true),"non-SYSTEM/missing token rejected");
        int reads=0;
        Check(!BrokerProcessTrust.IsFixedSystemProcess(image,()=>{reads++;return image;},()=>"S-1-5-18",()=>false) && reads==0,"already exited original process cannot be trusted");
        int liveness=0;
        Check(!BrokerProcessTrust.IsFixedSystemProcess(image,()=>image,()=>"S-1-5-18",()=>++liveness==1),"exit during trust check remains rejected");
        int attempts=0;
        Check(!BrokerProcessTrust.IsFixedSystemProcess(image,()=>{attempts++;throw new Win32Exception(5);},()=>"S-1-5-18",()=>true) && attempts==1,"image query error is fail-closed without retry/fallback");
        Check(!BrokerProcessTrust.IsFixedSystemProcess(image,()=>image,()=>throw new Win32Exception(5),()=>true),"primary token query error remains fail-closed");

        Guid run=Guid.NewGuid(); int read=0,closed=0,first=0; BrokerWorkerObservation? observed=null;
        var exited=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> pending=WorkerObservationPump.RunAsync(run,()=>{read++;throw new Exception("untrusted worker must not be read");},value=>observed=value,()=>closed++,()=>exited.Task,()=>first++,false);
        Check(!pending.IsCompleted && read==0 && closed==1 && first==1,"untrusted process closes private input and retains actual original exit wait");
        Check(observed is {Kind:"unknown",StartupFailure.Phase:"ProcessIdentity"} && observed.RunId==run,"synthesized trust failure keeps a specific bounded private diagnostic");
        ManagedBrokerWorker.ValidateObservation(observed!,run);
        Check(JsonSerializer.SerializeToUtf8Bytes(observed!.StartupFailure,ExperimentalBrokerStore.Json).Length<=512,"private identity diagnostic uses existing fixed-label bounded schema");
        exited.SetResult(0);
        Check(!await pending,"even zero exit cannot turn failed identity into confirmed normal worker");

        const string owner="S-1-5-21-101-202-303-1001";
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch"));
        string root=Path.Combine(scratch,"process-trust-"+Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            foreach(var phase in new[]{WorkerStartupPhase.ProcessIdentity,WorkerStartupPhase.DeviceOpen})
            {
                var runtime=new Runtime(phase); var broker=new ExperimentalBroker(owner,new(Path.Combine(root,phase+".db")),runtime);
                ExperimentalResponse Call(string operation,object payload)=>broker.Handle(JsonSerializer.SerializeToUtf8Bytes(new ExperimentalRequest {Version=new(2,0),RequestId=Guid.NewGuid(),Operation=operation,Payload=JsonSerializer.SerializeToElement(payload,ExperimentalBrokerStore.Json)},ExperimentalBrokerStore.Json),owner);
                var config=new ExperimentalConfiguration {SchemaVersion=2,Proxy=new(){Kind=ExperimentalProxyKind.HttpConnect,Ipv4="127.0.0.1",Port=7890},Rules=[new(){Executable=@"C:\Apps\edge-fixture.exe",Action=ExperimentalAction.Proxy}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
                Call("save",new ExperimentalSavePayload {ExpectedSavedRevision=0,Configuration=config});
                Check(Call("start",new ExperimentalStartPayload {ExpectedSavedRevision=1,DurationSeconds=60}).Success,"normal accepted start precedes private identity/error result");
                await runtime.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5)); await broker.ShutdownAsync();
                var state=Call("get_state",new{}).Payload!.Value.Deserialize<ExperimentalState>(ExperimentalBrokerStore.Json)!;
                string reason=phase==WorkerStartupPhase.ProcessIdentity?"worker_identity_unconfirmed":"worker_outcome_unknown";
                Check(state.State==ExperimentalRunState.Unknown && state.ReasonCode==reason,"unconfirmed exit preserves earlier specific Unknown: "+reason);
                Check(runtime.Authorizations==0 && runtime.Unloads==0 && state.SavedRevision==1,"untrusted/unconfirmed worker cannot authorize policy work, unload or lose config");
            }
        }
        finally
        {
            if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
            foreach(string file in Directory.GetFiles(root))File.Delete(file); Directory.Delete(root);
        }
        Console.WriteLine($"ALL {passed} PROCESS TRUST CHECKS PASSED; fake retained-handle policy/observation and project-local SQLite only; no process/native/device/network operations.");
        return passed;
    }
    private sealed class Runtime(WorkerStartupPhase phase):IBrokerRuntime
    {
        internal int Authorizations,Unloads;
        internal TaskCompletionSource Disposed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> HasUnknownExistingObjectsAsync()=>Task.FromResult(false);
        public Task LoadFreshDriverAsync()=>Task.CompletedTask;
        public Task UnloadOwnedDriverAsync(){Unloads++;return Task.CompletedTask;}
        public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start,Action<BrokerWorkerObservation> observe,CancellationToken beforeLaunch)
        {
            observe(new("unknown",start.RunId,null,false,false,false,true,new("Winflux.WorkerStartupFailure.v1",phase.ToString(),"Data",0,null,null)));
            return Task.FromResult<IBrokerWorker>(new Child(this));
        }
    }
    private sealed class Child(Runtime runtime):IBrokerWorker
    {
        public Task Completion=>Task.CompletedTask;
        public Task FirstObservation=>Task.CompletedTask;
        public bool ConfirmedNormalExit=>false;
        public Task AuthorizeStartAsync(Guid run,CancellationToken beforeLaunch){runtime.Authorizations++;return Task.CompletedTask;}
        public Task SendStopAsync(Guid run)=>Task.CompletedTask;
        public ValueTask DisposeAsync(){runtime.Disposed.TrySetResult();return ValueTask.CompletedTask;}
    }
}
