using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class ContinuousRunChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed=0;
        void Check(bool value,string name){if(!value)throw new Exception("FAILED: "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool refused=false;try{action();}catch(Exception e)when(e is JsonException or InvalidDataException){refused=true;}Check(refused,name);}
        const string owner="S-1-5-21-101-202-303-1001";
        var config=new ExperimentalConfiguration{SchemaVersion=2,Proxy=new(){Kind=ExperimentalProxyKind.HttpConnect,Ipv4="127.0.0.1",Port=7890},Rules=[new(){Executable=@"C:\Apps\edge-fixture.exe",Action=ExperimentalAction.Proxy}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
        Guid run=Guid.NewGuid();
        foreach(int? duration in new int?[]{null,1,600})
        {
            var intent=new PrivateWorkerRun("Winflux.Experimental.PrivateRun.v1",run,17,123,duration,config);
            byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(intent,ExperimentalBrokerStore.Json);
            using var json=JsonDocument.Parse(bytes);
            Check(json.RootElement.TryGetProperty("durationSeconds",out var field) && (duration is null?field.ValueKind==JsonValueKind.Null:field.GetInt32()==duration),"private duration field always present, including explicit null or legacy bound "+duration);
            var parsed=ExperimentalProtocol.Parse<PrivateWorkerRun>(bytes);
            BrokerRecovery.ValidateIntent(parsed,run,false,4);
            Check(parsed.DurationSeconds==duration,"old finite and new continuous protected intents remain recoverable without reinterpretation");
            string missing=Encoding.UTF8.GetString(bytes).Replace("\"durationSeconds\":"+(duration?.ToString()??"null")+",","");
            Reject(()=>ExperimentalProtocol.Parse<PrivateWorkerRun>(Encoding.UTF8.GetBytes(missing)),"private intent missing duration is rejected rather than treated as continuous");
        }
        foreach(int? value in new int?[]{null,1,600})Check(ExperimentalProtocol.IsValidDurationSeconds(value),"shared valid-duration rule accepts explicit opt-in/boundary");
        foreach(int value in new[]{-1,0,601})Check(!ExperimentalProtocol.IsValidDurationSeconds(value),"shared valid-duration rule preserves finite bounds");
        Check(ExperimentalHostCli.TryParseArguments(["--experimental-ipv4-host",@"C:\fixture.json"],out var original) && original!.DurationSeconds is null,"standalone original unbounded invocation remains unchanged");
        Check(ExperimentalHostCli.TryParseArguments(["--experimental-ipv4-host",@"C:\fixture.json","--experimental-duration-seconds","600"],out var finite) && finite!.DurationSeconds==600,"standalone explicit 600-second invocation remains unchanged");
        using(var stop=ExperimentalHostCli.CreateStopSource(null)){Check(!stop.IsCancellationRequested,"continuous source has no automatic duration cancellation");stop.Cancel();Check(stop.IsCancellationRequested,"continuous source still accepts manual Stop");}
        using(var stop=ExperimentalHostCli.CreateStopSource(600)){Check(!stop.IsCancellationRequested,"600-second source is not shortened to the broker observation threshold");stop.Cancel();}
        // No native factory/host can be reached until this production authorization helper returns.
        using(var input=new PendingInput())using(var stop=ExperimentalHostCli.CreateStopSource(null))
        {
            Task authorization=ManagedExperimentalWorker.ReadStartAuthorizationAsync(input,run,stop.Token);
            Check(!authorization.IsCompleted && !stop.IsCancellationRequested,"continuous preauthorization remains pending on original private channel without policy authorization");
            input.End();bool eof=false;try{await authorization;}catch(EndOfStreamException){eof=true;}
            Check(eof,"preauthorization EOF exits before application resolution/native policy work");
        }
        foreach(var command in new[]{new WorkerCommand("start",run,null,null),new WorkerCommand("stop",run,null,null),new WorkerCommand("start",Guid.NewGuid(),null,null),new WorkerCommand("start",run,600,null)})
        {
            using var frame=new MemoryStream();await BrokerPrivateFrames.WriteAsync(frame,command);frame.Position=0;bool authorized=true;
            try{await ManagedExperimentalWorker.ReadStartAuthorizationAsync(frame,run,CancellationToken.None);}catch(InvalidDataException){authorized=false;}
            Check(authorized==(command.Kind=="start"&&command.RunId==run&&command.DurationSeconds is null),"private start authorization remains exact and cannot smuggle duration/control changes");
        }
        using(var invalid=new MemoryStream())using(var stop=ExperimentalHostCli.CreateStopSource(null))
        {
            await BrokerPrivateFrames.WriteAsync(invalid,new WorkerCommand("stop",Guid.NewGuid(),null,null));invalid.Position=0;int unknown=0;
            await ManagedExperimentalWorker.ReadCooperativeStopAsync(invalid,run,stop.Cancel,()=>{unknown++;return Task.CompletedTask;});
            Check(unknown==1&&stop.IsCancellationRequested,"invalid private command still marks unknown and cancels a continuous run");
        }

        byte[] Request(string operation,object payload)=>JsonSerializer.SerializeToUtf8Bytes(new ExperimentalRequest{Version=new(2,0),RequestId=Guid.NewGuid(),Operation=operation,Payload=JsonSerializer.SerializeToElement(payload,ExperimentalBrokerStore.Json)},ExperimentalBrokerStore.Json);
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch"));string root=Path.Combine(scratch,"continuous-"+Guid.NewGuid());Directory.CreateDirectory(root);int serial=0;
        try
        {
            foreach(var trial in new[]{(Duration:(int?)null,Eof:false),(Duration:(int?)null,Eof:true),(Duration:(int?)600,Eof:false)})
            {
                var store=new ExperimentalBrokerStore(Path.Combine(root,$"state-{++serial}.db"));var runtime=new Runtime();var broker=new ExperimentalBroker(owner,store,runtime,observationDelay:_=>Task.CompletedTask);
                ExperimentalResponse Call(string operation,object payload)=>broker.Handle(Request(operation,payload),owner);
                Call("save",new ExperimentalSavePayload{ExpectedSavedRevision=0,Configuration=config});
                foreach(object bad in new object[]{new{expectedSavedRevision=1},new{expectedSavedRevision=1,durationSeconds=0},new{expectedSavedRevision=1,durationSeconds=601},new{expectedSavedRevision=1,durationSeconds="600"}})
                    Check(Call("start",bad).Error?.Code=="invalid_request"&&runtime.Loads==0,"missing/nonpositive/out-of-range/string duration cannot opt in or dispatch");
                var start=Call("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=trial.Duration});
                Check(start.Success,"explicit continuous or 600-second start accepted");
                await runtime.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var child=runtime.Child??throw new InvalidDataException("Ready worker absent.");
                var state=Call("get_state",new{}).Payload!.Value.Deserialize<ExperimentalState>(ExperimentalBrokerStore.Json)!;
                Check(state.State==ExperimentalRunState.Running&&runtime.Start!.DurationSeconds==trial.Duration&&!runtime.Child!.Completion.IsCompleted&&runtime.Child.Stops==0,"nullable mode reaches same original worker and runs until Stop; observation threshold does not cancel it");
                var persisted=new PrivateWorkerRun("Winflux.Experimental.PrivateRun.v1",state.RunId!.Value,17,123,trial.Duration,config);
                byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(persisted,ExperimentalBrokerStore.Json);store.ArchiveRecoveryIntent(persisted.RunId,bytes);
                Check(ExperimentalProtocol.Parse<PrivateWorkerRun>(bytes).DurationSeconds==trial.Duration,"bounded history accepts both old finite and continuous intent with exact mode");
                if(trial.Eof){using var eof=new MemoryStream();int unknown=0;await ManagedExperimentalWorker.ReadCooperativeStopAsync(eof,state.RunId.Value,child.RequestStop,()=>{unknown++;return Task.CompletedTask;});Check(unknown==0,"postauthorization EOF takes existing cooperative cancellation path");}
                else Check(Call("stop",new ExperimentalStopPayload{RunId=state.RunId}).Success,"correct manual Stop accepted in continuous/timed mode");
                await runtime.Cleaned.Task.WaitAsync(TimeSpan.FromSeconds(5));await broker.ShutdownAsync();
                state=Call("get_state",new{}).Payload!.Value.Deserialize<ExperimentalState>(ExperimentalBrokerStore.Json)!;
                Check(state.State==ExperimentalRunState.Stopped&&runtime.Unloads==1&&child.Disposed&&state.SavedRevision==1,"manual Stop/EOF completes original terminal/exit, owned cleanup and preserves saved config");
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();foreach(string file in Directory.GetFiles(root))File.Delete(file);Directory.Delete(root);}
        Console.WriteLine($"ALL {passed} CONTINUOUS RUN CHECKS PASSED; memory private channels, fake worker/runtime and project-local SQLite only; no native/process/network operations or ten-minute wait.");return passed;
    }
    private static TaskCompletionSource Signal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Runtime:IBrokerRuntime
    {
        internal int Loads,Unloads;internal BrokerWorkerStart? Start;internal Child? Child;internal TaskCompletionSource Ready=Signal(),Cleaned=Signal();
        public Task<bool> HasUnknownExistingObjectsAsync()=>Task.FromResult(false);
        public Task LoadFreshDriverAsync(){Loads++;return Task.CompletedTask;}
        public Task UnloadOwnedDriverAsync(){Unloads++;return Task.CompletedTask;}
        public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start,Action<BrokerWorkerObservation> observe,CancellationToken beforeLaunch){beforeLaunch.ThrowIfCancellationRequested();Start=start;Child=new(start,observe,this);return Task.FromResult<IBrokerWorker>(Child);}
    }
    private sealed class Child:IBrokerWorker
    {
        private readonly BrokerWorkerStart start;private readonly Action<BrokerWorkerObservation> observe;private readonly Runtime runtime;
        private readonly TaskCompletionSource exit=Signal(),first=Signal();private readonly CancellationTokenSource stop;private readonly CancellationTokenRegistration registration;
        internal bool Disposed;internal int Stops;
        internal Child(BrokerWorkerStart start,Action<BrokerWorkerObservation> observe,Runtime runtime){this.start=start;this.observe=observe;this.runtime=runtime;stop=ExperimentalHostCli.CreateStopSource(start.DurationSeconds);registration=stop.Token.Register(()=>{observe(new("terminal",start.RunId,1,false,true,true,false));ConfirmedNormalExit=true;first.TrySetResult();exit.TrySetResult();});}
        public Task Completion=>exit.Task;public Task FirstObservation=>first.Task;public bool ConfirmedNormalExit{get;private set;}
        public Task AuthorizeStartAsync(Guid run,CancellationToken beforeLaunch){beforeLaunch.ThrowIfCancellationRequested();if(run!=start.RunId)throw new InvalidDataException();observe(new("ready",run,1,true,false,false,false));first.TrySetResult();runtime.Ready.TrySetResult();return Task.CompletedTask;}
        internal void RequestStop(){if(Disposed)return;Stops++;stop.Cancel();}
        public Task SendStopAsync(Guid run){if(run!=start.RunId)throw new InvalidDataException();RequestStop();return Task.CompletedTask;}
        public async ValueTask DisposeAsync(){await exit.Task;registration.Dispose();stop.Dispose();Disposed=true;runtime.Cleaned.TrySetResult();}
    }
    private sealed class PendingInput:Stream
    {
        private readonly TaskCompletionSource<int> ended=new(TaskCreationOptions.RunContinuationsAsynchronously);internal void End()=>ended.TrySetResult(0);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)=>new(ended.Task.WaitAsync(cancellationToken));
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();public override void Flush(){}public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
