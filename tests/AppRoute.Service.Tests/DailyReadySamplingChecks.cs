using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyReadySamplingChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"ready-sampling-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            ReplyGate? blocked=null;
            using var f=new DailyWorkerChannelChecks.Fixture(root,1080,output=>blocked=new ReplyGate(output));
            try
            {
                var first=await f.Router.ReadObservationAsync(f.Output).WaitAsync(TimeSpan.FromSeconds(4));Check(first.Kind=="ready"&&first.GateOpen,"original first readiness uses valid open gate");
                var command=f.Prepare(1081);var reply=f.Router.Register(RoutingStore.Bytes(command),out _);await BrokerPrivateFrames.WriteAsync(f.Input,command);
                var observe=f.Router.ReadObservationAsync(f.Output);await blocked!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(f.Host.DailyCurrent!.Publication.NativeRevision==2&&f.Native.Activations==2,"native substitute ACK/query completed and current tuple is second generation before reply write");
                await Task.Delay(1200); // Existing one-second heartbeat has queued behind original reply writer.
                await BrokerPrivateFrames.WriteAsync(f.Input,new WorkerCommand("stop",f.Run,null,null));
                for(int i=0;i<100&&!f.Host.Completion.IsCompleted;i++)await Task.Delay(10);
                Check(f.Host.Completion.IsCompletedSuccessfully&&f.Host.NativeStopConfirmed&&!f.Host.RelayGateOpen&&!f.RunTask.IsCompleted,"original Stop completes independently while observation writer is occupied");
                blocked.Release.TrySetResult();var result=await reply.WaitAsync(TimeSpan.FromSeconds(3));Check(result.Outcome=="NativeReadback","retained original publication reply remains exactly correlated");
                var terminal=await observe.WaitAsync(TimeSpan.FromSeconds(3));
                Check(terminal.Kind=="terminal"&&terminal.NormalStopConfirmed&&!terminal.GateOpen,"queued heartbeat cannot emit ready with a closed gate before valid terminal");
                ManagedBrokerWorker.ValidateObservation(terminal,f.Run);Check(await f.RunTask.WaitAsync(TimeSpan.FromSeconds(3))==0,"worker preserves normal terminal and zero exit without weakening validation");
            }
            finally{blocked?.Release.TrySetResult();}
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} READY SAMPLING CHECKS PASSED; actual worker writer/reader/host with gated memory output, fake native and loopback listener; no process/SCM/device/WFP/external network.");
    }
    private sealed class ReplyGate(Stream output):Stream
    {
        internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int seen;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes,CancellationToken token=default)
        {
            if(bytes.Length>4)
            {
                using var json=JsonDocument.Parse(bytes);
                if(json.RootElement.TryGetProperty("schema",out var schema)&&schema.GetString()=="Winflux.Daily.PublishReply.v1"&&Interlocked.Exchange(ref seen,1)==0){Entered.TrySetResult();await Release.Task.WaitAsync(token);}
            }
            await output.WriteAsync(bytes,token);
        }
        public override Task FlushAsync(CancellationToken token)=>output.FlushAsync(token);public override void Flush()=>output.Flush();
        public override bool CanRead=>false;public override bool CanWrite=>true;public override bool CanSeek=>false;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] b,int o,int n)=>throw new NotSupportedException();public override void Write(byte[] b,int o,int n)=>throw new NotSupportedException();public override long Seek(long o,SeekOrigin s)=>throw new NotSupportedException();public override void SetLength(long n)=>throw new NotSupportedException();
    }
}
