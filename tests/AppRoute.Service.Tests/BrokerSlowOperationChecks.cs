using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class BrokerSlowOperationChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception("FAILED: " + name); passed++; Console.WriteLine("PASS " + name); }
        const string owner = "S-1-5-21-101-202-303-1001";
        var config = new ExperimentalConfiguration
        {
            SchemaVersion = 2, Proxy = new() { Kind = ExperimentalProxyKind.HttpConnect, Ipv4 = "127.0.0.1", Port = 7890 }, Rules = [new() { Executable = @"C:\Apps\edge-fixture.exe", Action = ExperimentalAction.Proxy }],
            Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true }
        };
        byte[] Request(string operation, object payload) => JsonSerializer.SerializeToUtf8Bytes(new ExperimentalRequest { Version = new(2,0), RequestId = Guid.NewGuid(), Operation = operation, Payload = JsonSerializer.SerializeToElement(payload, ExperimentalBrokerStore.Json) }, ExperimentalBrokerStore.Json);
        ExperimentalResponse Call(ExperimentalBroker broker, string operation, object payload) => broker.Handle(Request(operation,payload),owner);
        ExperimentalState State(ExperimentalBroker broker) => Call(broker,"get_state",new { }).Payload!.Value.Deserialize<ExperimentalState>(ExperimentalBrokerStore.Json)!;
        async Task Until(Func<bool> condition) { using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5)); while (!condition()) await Task.Delay(1,guard.Token); }
        string scratch = Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch"));
        string root = Path.Combine(scratch,"slow-"+Guid.NewGuid()); Directory.CreateDirectory(root); int serial = 0;
        (ExperimentalBroker Broker, Guid Run, byte[] Start) Start(Runtime runtime)
        {
            var broker = new ExperimentalBroker(owner,new(Path.Combine(root,$"state-{++serial}.db")),runtime,observationDelay:_ => Task.CompletedTask);
            Call(broker,"save",new ExperimentalSavePayload { ExpectedSavedRevision=0,Configuration=config });
            byte[] start=Request("start",new ExperimentalStartPayload { ExpectedSavedRevision=1,DurationSeconds=60 });
            var response=broker.Handle(start,owner);
            return (broker,response.Payload!.Value.Deserialize<ExperimentalAccepted>(ExperimentalBrokerStore.Json)!.RunId,start);
        }
        try
        {
            foreach (string phase in new[] { "driver_load","worker_launch","worker_authorize","worker_observation","driver_unload" })
            {
                var runtime=new Runtime(phase); var (broker,run,start)=Start(runtime);
                if (phase=="driver_unload") { await Until(()=>State(broker).State==ExperimentalRunState.Running); runtime.Child!.NormalExit(); }
                await Until(()=>State(broker).ReasonCode==phase+"_slow");
                Check(State(broker).State==(phase=="driver_unload"?ExperimentalRunState.Stopping:ExperimentalRunState.Starting),phase+": observation threshold reports phase without Unknown");
                Check(runtime.Child?.Stops is null or 0,phase+": slow observation does not prematurely cancel worker");
                Check(Call(broker,"start",new ExperimentalStartPayload { ExpectedSavedRevision=1,DurationSeconds=60 }).Error?.Code=="run_conflict" && broker.Handle(start,owner).Success && runtime.Loads==1,phase+": duplicate/new Start cannot replace original task");
                runtime.Release.SetResult();
                if (phase=="worker_observation") runtime.Child!.PublishReady();
                if (phase!="driver_unload")
                {
                    await Until(()=>State(broker).State==ExperimentalRunState.Running);
                    Check(State(broker).ReasonCode=="experimental_readback" && runtime.Child!.Authorizations==1,phase+": same late worker reaches Running on real fake readback");
                    Call(broker,"stop",new ExperimentalStopPayload { RunId=run });
                }
                await Until(()=>State(broker).State==ExperimentalRunState.Stopped); await broker.ShutdownAsync();
                Check(runtime.Loads==1 && runtime.Launches==1 && runtime.Unloads==1 && runtime.Child!.Disposed && State(broker).SavedRevision==1,phase+": late confirmed completion unloads exactly once and preserves draft");
            }
            foreach (string phase in new[] { "driver_load","worker_launch","worker_observation" })
            {
                var runtime=new Runtime(phase); var (broker,run,_)=Start(runtime);
                await Until(()=>State(broker).ReasonCode==phase+"_slow");
                Check(Call(broker,"stop",new ExperimentalStopPayload { RunId=run }).Success && State(broker).State==ExperimentalRunState.Stopping,phase+": explicit Stop retains normal cancellation semantics");
                if (phase!="worker_observation") Check(runtime.Unloads==0,phase+": no premature unload while original preparation still pending");
                runtime.Release.SetResult();
                await Until(()=>State(broker).State==ExperimentalRunState.Stopped); await broker.ShutdownAsync();
                Check(runtime.Unloads==1 && runtime.Launches==(phase=="driver_load"?0:1),phase+": late completion after Stop cleans owned driver without replacement");
                if (phase=="worker_launch") Check(runtime.Child!.Authorizations==0, "Stop during late launch never authorizes its worker to begin policy work");
            }
            foreach (string phase in new[] { "driver_load","driver_unload" })
            {
                var runtime=new Runtime(phase) { DefiniteError=true }; var (broker,run,_)=Start(runtime);
                if (phase=="driver_unload") { await Until(()=>State(broker).State==ExperimentalRunState.Running); runtime.Child!.NormalExit(); }
                await Until(()=>State(broker).ReasonCode==phase+"_slow"); runtime.Release.SetResult();
                await Until(()=>State(broker).ReasonCode==phase+"_failed");
                Check(State(broker).State==ExperimentalRunState.Unknown && State(broker).SavedRevision==1 && runtime.Loads==1,phase+": actual late error stays quarantined with precise phase");
                Check(Call(broker,"save",new ExperimentalSavePayload { ExpectedSavedRevision=1,Configuration=config }).Error?.Code=="outcome_unknown",phase+": true Unknown still forbids new Save");
                if (phase=="driver_unload")
                {
                    await Until(()=>runtime.Child!.Disposed);
                    Check(runtime.Unloads==1 && State(broker).State!=ExperimentalRunState.Stopped,"failed real unload cannot claim stopped even after normal worker exit");
                    Check(Call(broker,"stop",new ExperimentalStopPayload { RunId=run }).Success,"explicit collaborative recovery remains available after real error");
                    await runtime.RecoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(State(broker).State==ExperimentalRunState.Unknown && runtime.Unloads==1,"recovery retains its original verification; no replay of failed unload task");
                    runtime.RecoveryVerified.SetResult(); await Until(()=>State(broker).State==ExperimentalRunState.Stopped);
                    Check(State(broker).ReasonCode=="recovery_verified_stopped" && runtime.Recoveries==1,"only independent recovery proof clears genuine error");
                }
                await broker.ShutdownAsync();
            }
            // A broken private stop channel is real uncertainty, but a later trusted terminal and
            // actual original zero exit still permit cleanup of the driver that this broker owns.
            {
                var runtime=new Runtime("none") { StopChannelError=true }; var (broker,run,_)=Start(runtime);
                await Until(()=>State(broker).State==ExperimentalRunState.Running);
                Call(broker,"stop",new ExperimentalStopPayload { RunId=run });
                await Until(()=>State(broker).ReasonCode=="stop_channel_unknown");
                Check(runtime.Unloads==0,"real stop-channel error cannot unload before original terminal/exit");
                runtime.Child!.NormalExit(); await Until(()=>runtime.Child.Disposed); await broker.ShutdownAsync();
                Check(runtime.Unloads==1 && State(broker).State==ExperimentalRunState.Unknown && State(broker).ReasonCode=="stop_channel_unknown","confirmed original exit cleans owned driver without clearing unrelated real quarantine");
            }
        }
        finally
        {
            if (!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            foreach (string file in Directory.GetFiles(root)) File.Delete(file); Directory.Delete(root);
        }
        Console.WriteLine($"ALL {passed} SLOW ORIGINAL OPERATION CHECKS PASSED; fake runtime/worker, controlled observation threshold, project-local SQLite only; no native/process/network operations.");
        return passed;
    }
    private static TaskCompletionSource Signal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Runtime(string phase) : IBrokerRuntime
    {
        internal TaskCompletionSource Release=Signal(),RecoveryEntered=Signal(),RecoveryVerified=Signal();
        internal int Loads,Launches,Unloads,Recoveries;
        internal bool DefiniteError,StopChannelError;
        internal Child? Child;
        private async Task Step(string current)
        { if (phase!=current) return; await Release.Task; if (DefiniteError) throw new IOException("fixed fake definite failure"); }
        public Task<bool> HasUnknownExistingObjectsAsync()=>Task.FromResult(false);
        public async Task LoadFreshDriverAsync() { Interlocked.Increment(ref Loads); await Step("driver_load"); }
        public async Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start,Action<BrokerWorkerObservation> observe,CancellationToken beforeLaunch)
        { Interlocked.Increment(ref Launches); Child=new(start.RunId,observe,this); await Step("worker_launch"); return Child; }
        public async Task UnloadOwnedDriverAsync() { Interlocked.Increment(ref Unloads); await Step("driver_unload"); }
        public async Task RecoverAsync(ExperimentalState target) { Interlocked.Increment(ref Recoveries); RecoveryEntered.SetResult(); await RecoveryVerified.Task; }
        internal async Task Authorize(Child child,CancellationToken stop)
        { await Step("worker_authorize"); stop.ThrowIfCancellationRequested(); if (phase!="worker_observation") child.PublishReady(); }
    }
    private sealed class Child(Guid run,Action<BrokerWorkerObservation> observe,Runtime runtime) : IBrokerWorker
    {
        private readonly TaskCompletionSource first=Signal(),exit=Signal();
        internal int Authorizations,Stops;
        internal bool Disposed;
        public Task Completion=>exit.Task;
        public Task FirstObservation=>first.Task;
        public bool ConfirmedNormalExit { get; private set; }
        public async Task AuthorizeStartAsync(Guid id,CancellationToken stop) { if(id!=run)throw new Exception(); Authorizations++; await runtime.Authorize(this,stop); }
        public Task SendStopAsync(Guid id) { if(id!=run)throw new Exception(); Interlocked.Increment(ref Stops); if(runtime.StopChannelError)throw new IOException("fixed fake private channel error"); NormalExit(); return Task.CompletedTask; }
        internal void PublishReady() { observe(new("ready",run,1,true,false,false,false)); first.TrySetResult(); }
        internal void NormalExit() { if(exit.Task.IsCompleted)return; observe(new("terminal",run,1,false,true,true,false)); ConfirmedNormalExit=true; first.TrySetResult(); exit.TrySetResult(); }
        public async ValueTask DisposeAsync() { await exit.Task; Disposed=true; }
    }
}
