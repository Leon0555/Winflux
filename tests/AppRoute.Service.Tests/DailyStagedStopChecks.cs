using System.Buffers.Binary;
using System.Text;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyStagedStopChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Refuse(Action action,string name){bool refused=false;try{action();}catch(Exception e)when(e is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException){refused=true;}Check(refused,name);}
        Guid original=Guid.NewGuid();var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="A",Kind=ExperimentalProxyKind.Socks5,Ipv4="192.0.2.5",Port=1080};
        var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
        var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
        var p=new RoutePublication(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),2,2,config,[1,1,0,0,0,0,0,5,18,0,0,0],new(77,88,12345,0),_=>app);
        void Veto(DailyDriverSession session)=>Refuse(()=>session.Publish(p,1,original,()=>throw new DailyStageStopVetoException()),"explicit Stop veto retains same-session acknowledged candidate without Activate");
        using(var native=new Native(original))using(var session=new DailyDriverSession(native))
        {
            Veto(session);Refuse(()=>session.Publish(p,1,original,()=>{}),"Stop-only staged proof refuses another publication without erasing original lineage");var stopped=session.StopConfirmed(1,original);
            Check(stopped.State==ExperimentalDriverState.Stopped&&stopped.Revision==1&&stopped.ActivePublicationId==original&&stopped.StagedRevision==0&&stopped.StagedPublicationId==Guid.Empty,"single existing Stop clears original acknowledged Stage and proves old complete tuple stopped");
            Check(native.Stops==1&&native.Activations==0&&!native.Disposed,"staged Stop neither activates nor disposes original transport before caller release");
            Refuse(()=>session.StopConfirmed(1,original),"confirmed Stop cannot dispatch a duplicate Stop");Check(native.Stops==1,"repeated call keeps exactly one native Stop");
        }
        foreach(string fault in new[]{"active-token","active-revision","stage-token","stage-revision","state"})
        {
            using var native=new Native(original);using var session=new DailyDriverSession(native);Veto(session);native.QueryFault=fault;
            Refuse(()=>session.StopConfirmed(1,original),"fresh staged Stop query rejects wrong complete tuple/state");Check(native.Stops==0,"wrong query never dispatches Stop");
        }
        foreach(bool token in new[]{false,true})
        {
            using var native=new Native(original);using var session=new DailyDriverSession(native);Veto(session);
            Refuse(()=>session.StopConfirmed(token?1u:2u,token?Guid.NewGuid():original),"staged lineage rejects wrong caller active token/revision");Check(native.Stops==0,"wrong caller identity cannot stop another publication");
        }
        foreach(string fault in new[]{"lost-stage","wrong-stage-ack","wrong-prepared","generic-cancel","activate-rejected","lost-activate"})
        {
            using var native=new Native(original){PublishFault=fault};using var session=new DailyDriverSession(native);
            Refuse(()=>session.Publish(p,1,original,()=>{if(fault=="generic-cancel")throw new OperationCanceledException();if(fault is not("activate-rejected" or "lost-activate"))throw new DailyStageStopVetoException();}),"non-proven publish boundary remains failed");
            Refuse(()=>session.StopConfirmed(1,original),"lost ack/generic cancellation/possible Activate cannot use staged Stop proof");Check(native.Stops==0,"unproven publication cannot dispatch speculative Stop");
        }
        foreach(string fault in new[]{"lost-stop","wrong-stop-token","stop-leaves-stage","lost-final-query","wrong-final-token"})
        {
            using var native=new Native(original);using var session=new DailyDriverSession(native);Veto(session);native.StopFault=fault;
            Refuse(()=>session.StopConfirmed(1,original),"Stop ack/final Query failure never confirms stopped");Refuse(()=>session.StopConfirmed(1,original),"unconfirmed Stop is retained and never replayed");Check(native.Stops==1,"failed Stop path dispatches no second mutation");
        }
        using(var native=new Native(original))using(var session=new DailyDriverSession(native))
        {
            var active=session.Publish(p,1,original,()=>{});var stopped=session.StopConfirmed(active.Revision,active.ActivePublicationId);
            Check(stopped.State==ExperimentalDriverState.Stopped&&stopped.Revision==2&&stopped.ActivePublicationId==p.Token&&native.Stops==1&&native.Activations==1,"already activated second generation uses ordinary Stop on its current tuple");
        }
        using(var native=new Native(original))using(var session=new DailyDriverSession(native))using(var gate=new ManualResetEventSlim())
        {
            native.StageGate=gate;var publish=Task.Run(()=>{try{session.Publish(p,1,original,()=>throw new DailyStageStopVetoException());}catch(DailyStageStopVetoException){}});
            await native.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));var stop=Task.Run(()=>session.StopConfirmed(1,original));await Task.Delay(40);
            Check(!stop.IsCompleted&&native.Stops==0&&!native.Disposed,"Stop cannot escape original session lock while Stage call is in flight");gate.Set();await publish.WaitAsync(TimeSpan.FromSeconds(3));var stopped=await stop.WaitAsync(TimeSpan.FromSeconds(3));
            Check(stopped.State==ExperimentalDriverState.Stopped&&native.Stops==1,"only completed Stage ack/query and explicit veto permit the waiting original Stop");
        }
        using(var native=new Native(original))using(var session=new DailyDriverSession(native))using(var gate=new ManualResetEventSlim())
        {
            native.ActivateGate=gate;var publish=Task.Run(()=>session.Publish(p,1,original,()=>{}));await native.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));var stop=Task.Run(()=>{try{session.StopConfirmed(1,original);return false;}catch(Exception e)when(e is IOException or InvalidDataException){return true;}});await Task.Delay(40);
            Check(!stop.IsCompleted&&native.Stops==0,"in-flight Activate cannot be cancelled or labelled staged veto");gate.Set();await publish.WaitAsync(TimeSpan.FromSeconds(3));Check(await stop.WaitAsync(TimeSpan.FromSeconds(3))&&native.Stops==0,"old tuple after completed Activate is rejected without a Stop mutation");
        }
        Console.WriteLine($"ALL {passed} STAGED STOP CHECKS PASSED; original-session native transport substitutes only, no process/SCM/device/VM/WFP/network.");
    }
    private sealed class Native(Guid original):IExperimentalDriverTransport,IDisposable
    {
        private ulong active=1,staged;private Guid token=original,candidate;private bool stopped;internal int Stops,Activations;internal bool Disposed;internal string? PublishFault,QueryFault,StopFault;internal ManualResetEventSlim? StageGate,ActivateGate;internal TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DriverTransportResult Exchange(byte[] request)
        {
            var command=(DriverCommand)BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(12));uint status=0;
            if(command==DriverCommand.Stage){if(StageGate is{} gate){Entered.TrySetResult();gate.Wait();}staged=BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(32));candidate=DailyDriverWire.ReadToken(request.AsSpan(33176));if(PublishFault=="lost-stage")return new(false,31,[],0);}
            if(command==DriverCommand.Activate){Activations++;if(ActivateGate is{} gate){Entered.TrySetResult();gate.Wait();}if(PublishFault=="activate-rejected")status=0xC000000D;else{active=staged;token=candidate;staged=0;candidate=Guid.Empty;}if(PublishFault=="lost-activate")return new(false,31,[],0);}
            if(command==DriverCommand.Stop){Stops++;stopped=true;if(StopFault!="stop-leaves-stage"){staged=0;candidate=Guid.Empty;}if(StopFault=="lost-stop")return new(false,31,[],0);}
            if(command==DriverCommand.Query&&stopped&&StopFault=="lost-final-query")return new(false,31,[],0);
            ulong replyActive=active,replyStaged=staged;Guid replyToken=token,replyCandidate=candidate;
            var state=stopped?ExperimentalDriverState.Stopped:ExperimentalDriverState.Experimental;
            if(command==DriverCommand.Stage&&PublishFault=="wrong-stage-ack")replyCandidate=Guid.NewGuid();
            if(command==DriverCommand.Query&&staged>0&&PublishFault=="wrong-prepared")replyCandidate=Guid.NewGuid();
            if(command==DriverCommand.Query&&QueryFault is{} fault){if(fault=="active-token")replyToken=Guid.NewGuid();if(fault=="active-revision"){replyActive=0;replyToken=Guid.Empty;state=ExperimentalDriverState.Staged;}if(fault=="stage-token")replyCandidate=Guid.NewGuid();if(fault=="stage-revision")replyStaged++;if(fault=="state")state=ExperimentalDriverState.Stopped;}
            if(command==DriverCommand.Stop&&StopFault=="wrong-stop-token"||command==DriverCommand.Query&&stopped&&StopFault=="wrong-final-token")replyToken=Guid.NewGuid();
            byte[] reply=new byte[104];request.AsSpan(0,48).CopyTo(reply);BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8),104);BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(32),replyActive);reply.AsSpan(40,8).Clear();BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(48),status);BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(52),(uint)state);BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(56),7);BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(64),replyStaged);DailyDriverWire.TokenBytes(replyToken).CopyTo(reply,72);DailyDriverWire.TokenBytes(replyCandidate).CopyTo(reply,88);return new(true,0,reply,104);
        }
        public void Dispose()=>Disposed=true;
    }
}
