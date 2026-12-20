using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;
using Microsoft.Data.Sqlite;

internal static class DailyAttributedRuntimeChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool refused=false;try{action();}catch(Exception error)when(error is InvalidDataException or InvalidOperationException){refused=true;}Check(refused,name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"attributed-runtime-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            await using(var f=new Fixture(Path.Combine(root,"ownership")))
            {
                f.CanIdentify=false;
                var before=f.Store.Read();
                var start=f.Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=before.SavedRevision,DurationSeconds=null});
                Check(!f.Broker.Handle(start,Fixture.Owner).Success && f.AttemptedPort==0 && f.Created==0 &&
                    RoutingStore.Bytes(before).SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"owner probe rejects before run creation with saved state intact");
                f.CanIdentify=true;
                Check(!f.Broker.Handle(start,Fixture.Owner).Success && f.Created==0,"replaying a rejected start never activates the bridge");
                await f.Start();
                Check(f.Created==1,"manual retry rechecks availability and starts once");
                await f.Stop();
            }
            await using(var f=new Fixture(Path.Combine(root,"missing-rules")))
            {
                var current=f.Store.Read();
                string absent=Path.Combine(root,"MovedApp.exe");
                if(File.Exists(absent))throw new InvalidDataException();
                f.MovedPath=absent;
                DailyConfiguration WithMoved(bool enabled)=>current.SavedConfiguration! with{
                    Rules=current.SavedConfiguration!.Rules.Select((r,i)=>i==0?r with{Executable=absent,Enabled=enabled}:r).ToArray()};
                ExperimentalResponse Save(bool enabled)=>f.Broker.Handle(f.Request("save",new DailySavePayload(f.Store.Read().SavedRevision,WithMoved(enabled))),Fixture.Owner);
                Check(Save(true).Success,"existing configuration may contain an application that moved");
                var before=f.Store.Read();
                var request=f.Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=before.SavedRevision,DurationSeconds=null});
                var result=f.Broker.Handle(request,Fixture.Owner);
                Check(result.Error?.Code=="application_path_unavailable"&&f.AttemptedPort==0&&f.Runtime.Fresh&&
                    RoutingStore.Bytes(before).SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"missing enabled file refuses Start before listener, bridge or run acceptance");
                Check(Save(false).Success&&RoutingStore.Bytes(result).SequenceEqual(RoutingStore.Bytes(f.Broker.Handle(request,Fixture.Owner))),
                    "disable the stale path and save immediately, previous rejection replays exactly");
                await f.Start();
                var running=f.Store.Read();
                var active=f.Bridges.Single();
                Check(active.Policies.Count==1&&running.SavedConfiguration!.Rules[0].Enabled==false,"disabled missing executable does not prevent a fresh run");
                var apply=f.Request("apply",new DailyApplyPayload{RunId=running.RunId!.Value,ExpectedSavedRevision=running.SavedRevision,ExpectedActiveSavedRevision=running.ActiveSavedRevision!.Value,ExpectedPublicationId=running.ActivePublicationId!.Value,Configuration=WithMoved(true)});
                Check(f.Broker.Handle(apply,Fixture.Owner).Error?.Code=="application_path_unavailable"&&
                    f.Runtime.NativeGateVerified&&active.Policies.Count==1&&RoutingStore.Bytes(running).SequenceEqual(RoutingStore.Bytes(f.Store.Read())),
                    "invalid online application leaves the previous configuration, publication and running state intact");
                await f.Apply(current.SavedConfiguration!);
                Check(f.Store.Read().NativeRevision==2&&active.Policies.Count==2,"corrected online change succeeds without spending an extra generation");
                await f.Stop();
                Check(f.Store.Read().State==ExperimentalRunState.Stopped,"can stop normally after missing paths");
            }
            await CheckRelatedProcesses(Path.Combine(root,"related-processes"),Check);
            await using(var f=new Fixture(Path.Combine(root,"normal")))
            {
                Check(await f.Runtime.VerifyStoppedAsync()&&!f.Runtime.NativeGateVerified&&f.Created==0,"fresh runtime owns no run or bridge and grants no forwarding health");
                await f.Start();var first=f.Store.Read();var bridge=f.Bridges.Last();var destination=new IPEndPoint(IPAddress.Parse("1.1.1.1"),443);
                Check(first.State==ExperimentalRunState.Running&&first.NativeRevision==1&&f.Created==1&&bridge.Owner==Fixture.Owner&&bridge.Port>0&&f.Runtime.FormalApplyVerified,"ordinary broker Start prepares SQLite and one injected bridge/listener");
                Check(bridge.Policies.Count==1&&bridge.Policies[0].Rules.Select(r=>r.Action).SequenceEqual(new[]{DriverRuleAction.Proxy,DriverRuleAction.Proxy,DriverRuleAction.Direct,DriverRuleAction.Block,DriverRuleAction.Block,DriverRuleAction.Proxy}),"Start installs complete ordered first publication protocol policy before reporting healthy");
#if WINFLUX_ATTRIBUTED
                Check(AttributedBridge.CheckUdpOwnership(), "IPv4 UDP ownership rechecked on an exclusive loopback bind without sending a packet");
                await DailyDnsChecks.Run(Check);
                var protocolPlan = new ProtocolBlockPlan(bridge.Policies[0]);
                var clauses = protocolPlan.Clauses;
                var winners = new[] { DriverRuleAction.Proxy, DriverRuleAction.Proxy, DriverRuleAction.Block, DriverRuleAction.Proxy };
                Check(clauses.Select(c => c.RuleAction).SequenceEqual(winners.SelectMany(action => new[] { action, action })) &&
                    clauses.Select(c => c.NtPath).SequenceEqual(new[] { 0, 1, 3, 5 }.SelectMany(i =>
                        Enumerable.Repeat(bridge.Policies[0].Rules[i].ApplicationId.NtPath, 2))),
                    "Protocol plan preserves Proxy vs Block, skips Direct and keeps only the first match per application");
                Check(clauses.Chunk(2).All(pair =>
                    pair[0] is { Family: AddressFamily.InterNetwork, NonTcpOnly: true } &&
                    pair[1] is { Family: AddressFamily.InterNetworkV6, NonTcpOnly: false }) &&
                    protocolPlan.OwnerSid.SequenceEqual(bridge.Policies[0].OwnerSid),
                    "IPv4 non-TCP and IPv6 blocks retain the original owner and coverage for both actions");
#endif
                Reject(()=>f.Runtime.Prepare(first.SavedConfiguration!,first with{State=ExperimentalRunState.Unknown},2),"unknown base cannot prepare even when its copied identity fields resemble the active run");
                var original=bridge.Resolve(101,@"C:\Apps\a.exe",destination);Check(original is{Action:ExperimentalAction.Proxy,Context:not null}&&original.Context.Token==first.ActivePublicationId&&original.Context.Ordinal==0,"first matching enabled rule publishes frozen Proxy context");
                destination.Port=80;Check(original.Context!.Destination.Destination.Port==443,"original target is frozen independently of callback input");
                Check(bridge.Resolve(102,@"D:\Apps\b.exe",new(IPAddress.Parse("8.8.8.8"),8443)).Context is{Ordinal:1},"different application, destination and TCP port need no FN fixture list");
                Check(bridge.Resolve(103,@"C:\Apps\direct.exe",new(IPAddress.Parse("1.1.1.1"),443)).Action==ExperimentalAction.Direct&&bridge.Resolve(104,@"C:\Apps\block.exe",new(IPAddress.Parse("1.1.1.1"),443)).Action==ExperimentalAction.Block&&bridge.Resolve(105,@"C:\Other\unmatched.exe",new(IPAddress.Parse("1.1.1.1"),443)).Action==ExperimentalAction.Direct,"explicit Direct/Block and verified unlisted path preserve action model");
                Check(bridge.Resolve(77,Environment.ProcessPath!,new(IPAddress.Parse("1.1.1.1"),443)).Action==ExperimentalAction.Direct&&bridge.Resolve(106,Environment.ProcessPath!,new(IPAddress.Parse("1.1.1.1"),443)).Action==ExperimentalAction.Proxy,"service bypass requires both original PID and exact process image");
                Reject(()=>bridge.Resolve(77,@"C:\Other\wrong.exe",new(IPAddress.Parse("1.1.1.1"),443)),"self PID with wrong image cannot gain bypass");
                Reject(()=>bridge.Resolve(0,@"C:\Apps\a.exe",new(IPAddress.Parse("1.1.1.1"),443)),"unknown PID refused");
                Reject(()=>bridge.Resolve(101,"relative.exe",new(IPAddress.Parse("1.1.1.1"),443)),"noncanonical attributed path refused");
                Reject(()=>bridge.Resolve(101,@"C:\Apps\a.exe",new(IPAddress.Loopback,443)),"exempt original destination refused");
                var secondConfiguration=first.SavedConfiguration! with{Rules=first.SavedConfiguration!.Rules.Select((r,i)=>i==0?r with{UpstreamId=first.SavedConfiguration.Upstreams[1].Id}:r).ToArray()};
                await f.Apply(secondConfiguration);var second=f.Store.Read();var changed=bridge.Resolve(101,@"C:\Apps\a.exe",new(IPAddress.Parse("1.1.1.1"),443));
                Check(bridge.Policies.Count==2&&bridge.Policies[1].Relay==bridge.Policies[0].Relay,"same-run upstream edit synchronously replaces policy with the same owned listener binding");
                Check(second is{ApplyPhase:DailyApplyPhase.Confirmed,NativeRevision:2}&&second.RunId==first.RunId&&f.Created==1&&bridge.Port==f.Bridges.Single().Port&&changed.Context!.Token==second.ActivePublicationId&&changed.Context.Token!=original.Context.Token,"same runtime/listener switches new contexts only after ordinary broker confirmation");
                var blocked=second.SavedConfiguration! with{Rules=second.SavedConfiguration!.Rules.Select((r,i)=>i==0?r with{Action=ExperimentalAction.Block,UpstreamId=null}:r).ToArray()};await f.Apply(blocked);
                Check(bridge.Resolve(101,@"C:\Apps\a.exe",new(IPAddress.Parse("1.1.1.1"),443)).Action==ExperimentalAction.Block&&bridge.Resolve(102,@"D:\Apps\b.exe",new(IPAddress.Parse("8.8.8.8"),443)).Action==ExperimentalAction.Proxy,"Block change leaves independent application Proxy selection intact");
                Check(bridge.Policies.Count==3&&bridge.Policies[2].Rules[0].Action==DriverRuleAction.Block,"confirmed action edit installed candidate protocol policy");
#if WINFLUX_ATTRIBUTED
                var updatedClauses = new ProtocolBlockPlan(bridge.Policies[2]).Clauses;
                Check(updatedClauses[0].RuleAction == DriverRuleAction.Block && updatedClauses[1].RuleAction == DriverRuleAction.Block &&
                    clauses[0].RuleAction == DriverRuleAction.Proxy && clauses[1].RuleAction == DriverRuleAction.Proxy,
                    "Online Proxy to Block change updates both families without mutating the previous plan");
#endif
                using(var unclaimed=new TcpClient())
                {await unclaimed.ConnectAsync(IPAddress.Loopback,bridge.Port);await Closed(unclaimed);Check(f.Runtime.NativeGateVerified&&bridge.Completed.IsEmpty,"ordinary unattributed loopback socket closes without poisoning listener");}
                bridge.Claims.Enqueue(original.Context);
                using(var rejectedProxy=new TcpClient())
                {
                    await rejectedProxy.ConnectAsync(IPAddress.Loopback,bridge.Port);await Closed(rejectedProxy);await bridge.Retired.WaitAsync(TimeSpan.FromSeconds(3));
                    var records=f.Recent.Read(new(null,null,10));
                    Check(f.Runtime.NativeGateVerified&&records is{Availability:DailyConnectionAvailability.Available,ThroughSequence:1}&&records.Connections.Single().Outcome==DailyConnectionOutcome.Failed&&records.Connections.Single().UpstreamId==first.SavedConfiguration!.Upstreams[0].Id,"late original Proxy context resolves old map; ordinary refused upstream records failure without killing run");
                    Check(bridge.Completed.Count==1&&bridge.Completed.Single().Context==original.Context,"claimed flow completes once on the original bridge");
                }
                var beforeStop=f.Store.Read();await f.Stop();var stopped=f.Store.Read();
                Check(stopped is{State:ExperimentalRunState.Stopped,ApplyPhase:DailyApplyPhase.None,ApplyOperationId:null}&&stopped.RunId==beforeStop.RunId&&stopped.SavedRevision==beforeStop.SavedRevision&&bridge.Disposed&&!bridge.Healthy&&!bridge.Failure.IsCompleted&&await f.Runtime.VerifyStoppedAsync(),"normal Stop drains owned work and bridge without transport failure, preserving saved run identity");
                await f.Start();Check(f.Created==2&&f.Store.Read().RunId!=first.RunId&&f.Store.Read().NativeRevision==1&&f.Runtime.NativeGateVerified,"same service restarts with a new original bridge/instance and reset native generation");
                f.Bridges.Last().Fail();bool clean=await f.Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!clean&&!f.Runtime.NativeGateVerified&&!await f.Runtime.VerifyStoppedAsync(),"transport failure automatically closes original work but cannot claim confirmed normal Stop");
                Reject(()=>f.Runtime.StartAsync(Guid.NewGuid(),f.Store.Read().SavedRevision,f.Store.Read().SavedConfiguration!,null).GetAwaiter().GetResult(),"unknown previous run cannot be replaced");
            }
            await using(var f=new Fixture(Path.Combine(root,"dispose-failure")))
            {await f.Start();f.Bridges.Last().ThrowDispose=true;Check(!await f.Runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5))&&!await f.Runtime.VerifyStoppedAsync(),"bridge disposal failure remains Unknown");}
            await using(var f=new Fixture(Path.Combine(root,"timed")))
            {
                await f.Start(1);Check(await f.Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5)),"existing internal finite duration stops the same original owned run");
                var elapsed=System.Diagnostics.Stopwatch.StartNew();while(elapsed.Elapsed<TimeSpan.FromSeconds(3)&&f.Store.Read().State!=ExperimentalRunState.Stopped)await Task.Delay(10);
                Check(f.Store.Read() is{State:ExperimentalRunState.Stopped,ApplyPhase:DailyApplyPhase.None,ApplyOperationId:null},"normal timed completion persists confirmed stopped markers");
            }
            await using(var f=new Fixture(Path.Combine(root,"policy-start-failure"),b=>b.ThrowPolicy=true))
            {
                await f.Start(confirm:false);var bridge=f.Bridges.Single();
                Check(!await f.Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5))&&bridge.Disposed&&bridge.Policies.Count==1&&!f.Runtime.NativeGateVerified&&f.Store.Read().State==ExperimentalRunState.Unknown,"startup policy failure disposes original bridge and never confirms Running or Stopped");
            }
            await using(var f=new Fixture(Path.Combine(root,"policy-apply-failure")))
            {
                await f.Start();var before=f.Store.Read();var bridge=f.Bridges.Single();
                var config=before.SavedConfiguration! with{Rules=before.SavedConfiguration!.Rules.Select((r,i)=>i==0?r with{Action=ExperimentalAction.Block,UpstreamId=null}:r).ToArray()};
                bool priorDuringReplacement=false;
                bridge.OnPolicy=()=>priorDuringReplacement=bridge.Resolve(101,@"C:\Apps\a.exe",new(IPAddress.Parse("1.1.1.1"),443)).Context?.Token==before.ActivePublicationId;
                bridge.ThrowPolicy=true;await f.Apply(config,confirm:false);
                Check(!await f.Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5))&&bridge.Disposed&&priorDuringReplacement&&bridge.Policies.Count==2,"uncertain policy replacement sees only prior TCP snapshot then stops original resources without retry");
                var after=f.Store.Read();Check(after.State==ExperimentalRunState.Unknown&&after.ApplyPhase==DailyApplyPhase.Unknown&&after.SavedRevision==before.SavedRevision+1&&after.SavedConfiguration!.Rules[0].Action==ExperimentalAction.Block&&!f.Runtime.FormalApplyVerified,"failed Apply keeps saved edit but cannot confirm candidate or healthy old policy");
            }
            await using(var f=new Fixture(Path.Combine(root,"policy-stop-wins")))
            {
                await f.Start();var before=f.Store.Read();var bridge=f.Bridges.Single();
                var candidate=f.Runtime.Prepare(before.SavedConfiguration!,before,before.SavedRevision+1);
                Check(await f.Runtime.PublishAsync(candidate,before,()=>true)==PublishOutcome.Unknown&&bridge.Policies.Count==1,"Stop already requested prevents any candidate protocol replacement");
                bridge.OnPolicy=()=>{_=f.Runtime.StopAsync();};
                Check(await f.Runtime.PublishAsync(candidate,before,()=>false)==PublishOutcome.Unknown&&!f.Runtime.IsPublished(candidate)&&bridge.Policies.Count==2,"Stop latched during replacement prevents publishing candidate");
                Check(!await f.Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5))&&bridge.Disposed,"postreplacement Stop uncertainty retains conservative completion and disposes once");
            }
            int attempts=0;
            await using(var f=new Fixture(Path.Combine(root,"first-open-1450"),createFailure:()=>attempts++==0?new DailyDriverOpenException(1450):null))
            {
                await f.Start(confirm:false);
                Check(await f.Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5))&&await f.Runtime.VerifyStoppedAsync()&&f.Runtime.CompletionReason=="daily_driver_open_failed_1450"&&!f.Runtime.NativeGateVerified&&f.Created==0,"typed first-open 1450 with no acquired bridge and verified cleanup completes safely");
                using(var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp)){socket.Bind(new IPEndPoint(IPAddress.Loopback,f.AttemptedPort));Check(true,"failed first-open original listener has actually released its port");}
                var elapsed=System.Diagnostics.Stopwatch.StartNew();while(elapsed.Elapsed<TimeSpan.FromSeconds(3)&&f.Store.Read().State!=ExperimentalRunState.Stopped)await Task.Delay(10);
                var stopped=f.Store.Read();Check(stopped.State==ExperimentalRunState.Stopped&&stopped.ReasonCode=="daily_driver_open_failed_1450"&&stopped.SavedConfiguration is not null&&stopped.SavedRevision==1,"existing broker completion persists stopped with exact error reason and saved configuration");
                await f.Start();Check(f.Store.Read().State==ExperimentalRunState.Running&&f.Store.Read().RunId!=stopped.RunId&&f.Runtime.CompletionReason is null&&f.Created==1,"normal retry starts a new run and clears prior first-open reason");
            }
            foreach(var failure in new Exception[]{new System.ComponentModel.Win32Exception(1450),new IOException("unknown construction failure")})
            {
                await using var f=new Fixture(Path.Combine(root,"unknown-open-"+Guid.NewGuid().ToString("N")),createFailure:()=>failure);
                await f.Start(confirm:false);
                Check(!await f.Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5))&&!await f.Runtime.VerifyStoppedAsync()&&f.Runtime.CompletionReason is null&&f.Store.Read().State==ExperimentalRunState.Unknown,"generic Win32/unknown construction failure remains Unknown even with no returned bridge");
                Reject(()=>f.Runtime.StartAsync(Guid.NewGuid(),1,f.Store.Read().SavedConfiguration!,null).GetAwaiter().GetResult(),"uncertain constructor failure cannot be replaced by a new run");
            }
            await using(var f=new Fixture(Path.Combine(root,"typed-after-open"),b=>b.PolicyError=new DailyDriverOpenException(1450)))
            {
                await f.Start(confirm:false);Check(!await f.Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5))&&f.Bridges.Single().Disposed&&f.Runtime.CompletionReason is null,"same typed exception after bridge creation cannot authorize safe first-open completion");
            }
            await using(var f=new Fixture(Path.Combine(root,"restart-during-open-cleanup"),createFailure:()=>new DailyDriverOpenException(1450)))
            {
                f.TraceTransitions();
                await f.Start(confirm:false);await f.WaitStopped();
                var pending=f.Trace().Single(s=>s.State==ExperimentalRunState.Stopping);
                Check(pending.ReasonCode=="daily_start_cleanup_pending_1450","failed first open persists a distinct bounded cleanup marker");
                var closed=f.Store.Read();
                await f.Broker.ShutdownAsync();
                Check(RoutingStore.Bytes(closed).SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"service shutdown preserves closed run and failure details");
                byte[] stop=f.Request("stop",new ExperimentalStopPayload{RunId=pending.RunId!.Value});
                int checks=0;
                bool absent=false;
                RoutingBroker Restart(DailyRoutingState prior)
                {
                    f.Store.WriteState(prior);
                    var next=new AppRoutingRuntime(f.Store,Fixture.Owner,new RecentConnections(),()=>true,(_,_,_)=>throw new Exception("Unexpected dispatch"));
                    return new RoutingBroker(Fixture.Owner,f.Store,next,verifyPreviousExit:()=>{
                        checks++;
                        if(!absent)throw new IOException("Substitute cannot verify original exit");
                    });
                }
                var blocked=Restart(pending);
                await blocked.InitializeAsync();
                Check(f.Store.Read().State==ExperimentalRunState.Unknown&&checks==1,"new empty runtime cannot certify a previous listener");
                Check(blocked.Handle(stop,Fixture.Owner).Error?.Code=="outcome_unknown"&&f.Store.Read().State==ExperimentalRunState.Unknown,"ambiguous exit stays unknown after manual stop");
                await blocked.ShutdownAsync();
                Check(f.Store.Read().State==ExperimentalRunState.Unknown&&f.Store.Read().ReasonCode==pending.ReasonCode,"shutdown cannot turn an ambiguous failed open into stopped");
                absent=true;
                var reopened=Restart(f.Store.Read());
                await reopened.InitializeAsync();
                Check(RoutingStore.Bytes(closed).SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"fresh process proof recovers the exact run, driver error, configuration and revision");
                Check(reopened.Handle(stop,Fixture.Owner).Error?.Code=="outcome_unknown","replayed refusal does not dispatch operations even after recovery");
                absent=false;
                var retry=Restart(pending);
                absent=true;
                var manual=f.Request("stop",new ExperimentalStopPayload{RunId=pending.RunId.Value});
                Check(retry.Handle(manual,Fixture.Owner).Success&&RoutingStore.Bytes(closed).SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"fresh manual stop rechecks the original exit before recovering");
                var legacy=Restart(pending with{ReasonCode="daily_start_cleanup_pending"});
                Check(f.Store.Read() is {State:ExperimentalRunState.Stopped,ReasonCode:"daily_driver_open_failed"},"legacy blocked receipt recovers without fabricating an error number");
                var change=f.Request("save",new DailySavePayload(pending.SavedRevision,pending.SavedConfiguration!));
                Check(legacy.Handle(change,Fixture.Owner).Success&&f.Store.Read().ReasonCode=="daily_driver_open_failed","editing remains available after recovery");
                int priorChecks=checks;
                foreach(var unrelated in new[]{pending with{ReasonCode="daily_stop_requested"},pending with{ReasonCode="daily_start_cleanup_pending_12xyz"},
                    pending with{RunId=Guid.NewGuid()},pending with{State=ExperimentalRunState.Starting}})
                {
                    var broker=Restart(unrelated);
                    await broker.InitializeAsync();await broker.ShutdownAsync();
                    Check(f.Store.Read().State==ExperimentalRunState.Unknown&&checks==priorChecks,"unrelated, unprepared or unproven run cannot recover by marker alone");
                }
                // A fresh runtime can only speak for its own sockets. Even an explicit
                // Stop for another interrupted run needs proof that the old broker exited.
                absent=false;
                var interrupted=Restart(pending with{ReasonCode="daily_stop_requested"});
                var verify=f.Request("stop",new ExperimentalStopPayload{RunId=pending.RunId.Value});
                var denied=interrupted.Handle(verify,Fixture.Owner);
                await interrupted.Pending;
                Check(denied.Error?.Code=="outcome_unknown"&&checks==priorChecks+1&&f.Store.Read().State==ExperimentalRunState.Unknown,
                    "manual stop after generic interruption cannot rely on a fresh runtime alone");
                absent=true;
                Check(interrupted.Handle(verify,Fixture.Owner).Error?.Code=="outcome_unknown"&&checks==priorChecks+1,
                    "replaying an unverified stop preserves its original result");
                var again=f.Request("stop",new ExperimentalStopPayload{RunId=pending.RunId.Value});
                Check(interrupted.Handle(again,Fixture.Owner).Success&&checks==priorChecks+2&&
                    f.Store.Read() is {State:ExperimentalRunState.Stopped,ReasonCode:"daily_stopped"},
                    "manual retry verifies original broker exit without inventing a first-open error");
                f.Store.WriteState(closed);
            }
            int blockedAttempts=0;
            await using(var f=new Fixture(Path.Combine(root,"blocked-operations"),createFailure:()=>blockedAttempts++<2?new DailyDriverOpenException(1450):null))
            {
                f.TraceTransitions();
                for(int attempt=0;attempt<2;attempt++)
                {
                    await f.Start(confirm:false);await f.WaitStopped();var before=f.Store.Read();
                    var edited=before.SavedConfiguration! with{Upstreams=before.SavedConfiguration!.Upstreams.Select((p,i)=>i==0?p with{Name="saved-after-block-"+attempt}:p).ToArray()};
                    Check(f.Broker.Handle(f.Request("save",new DailySavePayload(before.SavedRevision,edited)),Fixture.Owner).Success&&f.Store.Read().SavedRevision==before.SavedRevision+1,"blocked start still permits saved configuration edits after confirmed cleanup");
                    var saved=f.Store.Read();
                    Check(saved.State==ExperimentalRunState.Stopped && saved.RunId==before.RunId && saved.ReasonCode=="daily_driver_open_failed_1450","saving a draft must not clear a confirmed driver failure");
                }
                var prior=f.Store.Read();
                var result=await f.Broker.HandleAsync(f.Request("test_upstream",new DailyTestUpstreamPayload(prior.SavedConfiguration!.Upstreams[0].Id,prior.SavedRevision)),Fixture.Owner);
                Check(result.Success&&result.Payload!.Value.Deserialize<DailyTestUpstreamResult>(RoutingStore.Json) is{Outcome:DailyTestOutcome.Failed,ReasonCode:"probe_connect_failed"}&&RoutingStore.Bytes(prior).SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"TestUpstream remains callable after blocked starts with structured local refusal and unchanged engine state");
                Check(!f.Transitions().Contains(ExperimentalRunState.Unknown),"known first-open cleanup never persists transient Unknown across two blocked attempts");
                await f.Start();Check(f.Store.Read().ActiveSavedRevision==prior.SavedRevision&&f.Store.Read().ActiveConfiguration!.Upstreams[0].Name=="saved-after-block-1","successful third Start uses latest saved edits after two independent blocked runs");
                Check(f.Store.Read().ReasonCode!="daily_driver_open_failed_1450","successful retry clears prior driver failure");
                await f.Stop();Check(f.Store.Read().State==ExperimentalRunState.Stopped&&await f.Runtime.VerifyStoppedAsync(),"successful retry retains normal confirmed Stop");
            }
            Fixture? racing=null;ExperimentalResponse? stopReply=null;byte[]? stopRequest=null;
            await using(var f=new Fixture(Path.Combine(root,"blocked-with-stop"),createFailure:()=>
            {
                var state=racing!.Store.Read();stopRequest=racing.Request("stop",new ExperimentalStopPayload{RunId=state.RunId!.Value});
                stopReply=racing.Broker.Handle(stopRequest,Fixture.Owner);return new DailyDriverOpenException(1450);
            }))
            {
                racing=f;f.TraceTransitions();await f.Start(confirm:false);await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));await f.WaitStopped();
                Check(stopReply?.Success==true&&f.Store.Read().ReasonCode=="daily_driver_open_failed_1450"&&await f.Runtime.VerifyStoppedAsync(),"Stop accepted during failed original Start settles the same run with exact blocked-open reason");
                Check(!f.Transitions().Contains(ExperimentalRunState.Unknown),"concurrent blocked Start and Stop expose pending transitions rather than transient Unknown");
                var snapshot=RoutingStore.Bytes(f.Store.Read());Check(f.Broker.Handle(stopRequest!,Fixture.Owner).Success&&snapshot.SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"same Stop request replay causes no repeated cleanup or state change");
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();for(int attempt=0;;attempt++){try{Directory.Delete(root,true);break;}catch(IOException)when(attempt<39){await Task.Delay(25);}}}
        Console.WriteLine($"ALL {passed} ATTRIBUTED RUNTIME CHECKS PASSED. Real broker/SQLite/listener, injected bridge, loopback proxy acceptance and refusal. No external network, driver or SCM.");
    }
#if ASTRYX_CHECKS
    // Launch only this suite's own companion. No installed application is opened or reconfigured.
    internal static async Task ProcessPairAsync()
    {
        static void Check(bool ok,string step)
        {
            if(!ok)throw new InvalidDataException(step);
            Console.WriteLine("PASS "+step);
        }
        using var parent=Process.GetCurrentProcess();
        string main=Environment.ProcessPath!;
        string dll=typeof(DailyAttributedRuntimeChecks).Assembly.Location;
        string apphost=Path.ChangeExtension(dll,".exe");
        bool runningAppHost=main.Equals(apphost,StringComparison.OrdinalIgnoreCase);
        var dotnet=Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
            "..","..","..","dotnet.exe"));
        var info=new ProcessStartInfo(runningAppHost?dotnet:apphost)
        {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true
        };
        if(runningAppHost) info.ArgumentList.Add(dll);
        info.ArgumentList.Add("--astryx-pair-worker");
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch"));
        string dir=Path.Combine(scratch,"related-"+Guid.NewGuid().ToString("N"));
        using var child=Process.Start(info)??throw new InvalidOperationException("Worker did not start");
        try
        {
            string? ready=await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(ready==child.Id.ToString()&&child.MainWindowHandle==IntPtr.Zero&&child.SessionId==parent.SessionId,
                "independent worker starts without a window in the same session");
            string worker=child.MainModule!.FileName;
            var pair=AppProcesses.Snapshot().Where(x=>x.pid==child.Id||x.pid==parent.Id).ToDictionary(x=>x.pid);
            var apps=AppProcesses.Group(new[]{
                new AppProcesses.Item(parent.Id,pair[parent.Id].parent,parent.StartTime.ToFileTimeUtc(),main,parent.MainWindowHandle!=IntPtr.Zero),
                new AppProcesses.Item(child.Id,pair[child.Id].parent,child.StartTime.ToFileTimeUtc(),worker,false)});
            Check(apps.Length==2&&apps.Single(a=>a.Path==worker) is {Background:true,Parents:[var owner]}&&owner==main,
                "picker groups only the two fixture paths and associates the live worker with its parent");
            string desktopId=WindowsDriverApplicationIds.Resolve(main).NtPath;
            string workerId=WindowsDriverApplicationIds.Resolve(worker).NtPath;
            Check(desktopId!=workerId,
                "both executables have distinct Windows application IDs");

            await using var f=new Fixture(dir,realApplicationIds:true);
            var saved=f.Store.Read();
            var config=saved.SavedConfiguration!;
            var desktop=config.Rules[0] with {Executable=main};
            var background=config.Rules[1] with {Executable=worker};
            var first=config with {Rules=[desktop]};
            var save=f.Request("save",new DailySavePayload(saved.SavedRevision,first));
            Check(f.Broker.Handle(save,Fixture.Owner).Success,"isolated SQLite contains only the parent rule");
            await f.Start();
            var bridge=f.Bridges.Single();
            var destination=new IPEndPoint(IPAddress.Parse("203.0.113.7"),443);
            AttributedDecision Decide(Process p,string path)=>bridge.Resolve(p.Id,path,destination);
            Check(Decide(parent,main).Action==ExperimentalAction.Proxy&&Decide(child,worker).Action==ExperimentalAction.Direct,
                "unselected worker remains direct");
            await f.Apply(config with {Rules=[desktop,background]});
            var before=f.Store.Read();
            var old=Decide(child,worker).Context!;
            static Guid? Route(DailyRoutingState state,DailyRedirectContext context)
            {
                if(context.Token!=state.ActivePublicationId||context.Revision!=(ulong)state.NativeRevision!.Value)
                    throw new InvalidDataException("Mismatched publication");
                return state.ActiveConfiguration!.Rules.Where(r=>r.Enabled).ElementAt((int)context.Ordinal).UpstreamId;
            }
            Check(Route(before,Decide(parent,main).Context!)==config.Upstreams[0].Id&&
                  Route(before,old)==config.Upstreams[1].Id&&
                  bridge.Policies.Last().Rules.Select(r=>r.ApplicationId.NtPath).SequenceEqual(new[]{desktopId,workerId}),
                "same destination maps parent to A and worker to B, with two policy entries");
            await f.Apply(config with {Rules=[desktop,background with {UpstreamId=desktop.UpstreamId}]});
            var after=f.Store.Read();
            Check(before.RunId==after.RunId&&before.ActivePublicationId!=after.ActivePublicationId&&
                  Route(after,Decide(parent,main).Context!)==config.Upstreams[0].Id&&
                  Route(after,Decide(child,worker).Context!)==config.Upstreams[0].Id&&Route(before,old)==config.Upstreams[1].Id,
                "online worker switch B to A changes new decisions and preserves the earlier B context");
            await f.Apply(config with {Rules=[desktop,background with {Action=ExperimentalAction.Block,UpstreamId=null}]});
            Check(Decide(child,worker).Action==ExperimentalAction.Block&&Decide(parent,main).Action==ExperimentalAction.Proxy,
                "blocking the worker leaves parent routing intact");
            await f.Stop();
            Check(f.Store.Read().State==ExperimentalRunState.Stopped&&bridge.Disposed,
                "isolated runtime stopped with substitute bridge released");
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if(Directory.Exists(dir)&&Path.GetDirectoryName(Path.GetFullPath(dir))==scratch)Directory.Delete(dir,true);
        }
        Check(child.ExitCode==0,"fixture worker exited normally");
        Console.WriteLine("Real test process pair, simulated destination and injected bridge. No driver, external TCP or real account.");
    }
#endif
    private static async Task CheckRelatedProcesses(string directory,Action<bool,string> check)
    {
        // Synthetic paths. Only the owned loopback listener sees the CONNECT request.
        const string desktop=@"C:\Apps\Example\desktop.exe";
        const string worker=@"C:\Apps\Example\bin\v2\worker.exe";
        const string previous=@"C:\Apps\Example\bin\v1\worker.exe";
        await using var f=new Fixture(directory);
        using var proxy=new TcpListener(IPAddress.Loopback,0);
        proxy.Start();
        var saved=f.Store.Read();
        var original=saved.SavedConfiguration!;
        var upstream=original.Upstreams[0] with {Port=((IPEndPoint)proxy.LocalEndpoint).Port};
        var main=original.Rules[0] with {Executable=desktop};
        var child=main with {Id=Guid.NewGuid(),Executable=worker};
        var onlyDesktop=original with {Upstreams=[upstream],Rules=[main]};
        var save=f.Request("save",new DailySavePayload(saved.SavedRevision,onlyDesktop));
        check(f.Broker.Handle(save,Fixture.Owner).Success,"saved desktop-only rule for multi-process application");
        await f.Start();
        var bridge=f.Bridges.Single();
        var destination=new IPEndPoint(IPAddress.Parse("203.0.113.7"),443);
        check(bridge.Resolve(201,desktop,destination).Action==ExperimentalAction.Proxy &&
              bridge.Resolve(202,worker,destination).Action==ExperimentalAction.Direct,
              "desktop-only selection does not implicitly proxy a separate worker");
        await f.Apply(onlyDesktop with {Rules=[main,child]});
        var decision=bridge.Resolve(202,worker,destination);
        check(decision is {Action:ExperimentalAction.Proxy,Context:{Ordinal:1}} &&
              bridge.Resolve(203,previous,destination).Action==ExperimentalAction.Direct &&
              bridge.Resolve(204,worker.ToUpperInvariant(),destination).Action==ExperimentalAction.Proxy,
              "Apply covers the selected worker path but not a different version with the same file name");

        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct=timeout.Token;
        bridge.Claims.Enqueue(decision.Context!);
        using var client=new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback,bridge.Port,ct);
        var response=client.GetStream();
        using var server=await proxy.AcceptTcpClientAsync(ct);
        var connect="CONNECT 203.0.113.7:443 HTTP/1.1\r\nHost: 203.0.113.7:443\r\n\r\n"u8.ToArray();
        var received=new byte[connect.Length];
        await server.GetStream().ReadExactlyAsync(received,ct);
        check(received.SequenceEqual(connect),"worker reaches the chosen HTTP proxy on loopback");
        await server.GetStream().WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(),ct);
        // The proxy accepted the tunnel but closed before sending any application data.
        server.Client.Shutdown(SocketShutdown.Send);
        check(await response.ReadAsync(new byte[1],ct)==0,
              "worker receives EOF without any application data");
        client.Client.Shutdown(SocketShutdown.Send);
        await bridge.Retired.WaitAsync(ct);
        var row=f.Recent.Read(new(null,null,10)).Connections.Single();
        check(row.RuleId==child.Id && row.Executable==worker && row.UpstreamId==upstream.Id &&
              row.Outcome==DailyConnectionOutcome.Succeeded,
              "successful worker handshake is recorded even with zero application response bytes");
        await f.Apply(onlyDesktop with {Rules=[main,child with {Enabled=false}]});
        check(bridge.Resolve(201,desktop,destination).Action==ExperimentalAction.Proxy &&
              bridge.Resolve(202,worker,destination).Action==ExperimentalAction.Direct,
              "disabling the worker affects new decisions independently of the desktop");
        await f.Stop();
    }
    private static async Task Closed(TcpClient client)
    {try{if(await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(3))!=0)throw new Exception("Unexpected relay data");}catch(IOException error)when(error.InnerException is SocketException{SocketErrorCode:SocketError.ConnectionReset}){}}
    private sealed class Fixture:IAsyncDisposable
    {
        internal const string Owner="S-1-5-21-101-202-303-1001";
        internal bool CanIdentify=true;
        internal string? MovedPath;
        internal readonly RoutingStore Store;internal readonly RecentConnections Recent=new();internal readonly AppRoutingRuntime Runtime;internal readonly RoutingBroker Broker;internal readonly List<Bridge> Bridges=[];internal int Created,AttemptedPort;private readonly string database;
        private readonly Socket unavailableProxy=new(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp){ExclusiveAddressUse=true};
        internal Fixture(string folder,Action<Bridge>? configure=null,Func<Exception?>? createFailure=null,bool realApplicationIds=false)
        {
            Directory.CreateDirectory(folder);database=Path.Combine(folder,"experiment.db");Store=RoutingStore.CreateOffline(database,Owner);unavailableProxy.Bind(new IPEndPoint(IPAddress.Loopback,0));
            DriverApplicationId Resolve(string path)=>realApplicationIds||path==MovedPath
                ?WindowsDriverApplicationIds.Resolve(path)
                :DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\"+Path.GetFileName(path).ToLowerInvariant()+'\0'));
            Runtime=new(Store,Owner,Recent,()=>CanIdentify,(port,owner,resolve)=>{AttemptedPort=port;if(createFailure?.Invoke() is{} error)throw error;var bridge=new Bridge(port,owner,resolve);configure?.Invoke(bridge);Bridges.Add(bridge);Created++;return bridge;},Resolve,()=>new(77,88));Broker=new(Owner,Store,Runtime,recent:Recent);
            var a=new DailyUpstream{Id=Guid.NewGuid(),Name="A",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="127.0.0.1",Port=((IPEndPoint)unavailableProxy.LocalEndPoint!).Port};var b=a with{Id=Guid.NewGuid(),Name="B",Kind=ExperimentalProxyKind.Socks5};
            DailyRule Rule(string path,ExperimentalAction action,Guid? upstream)=>new(){Id=Guid.NewGuid(),Executable=path,Enabled=true,Action=action,UpstreamId=upstream};
            var configuration=new DailyConfiguration{SchemaVersion=3,Upstreams=[a,b],Rules=[Rule(@"C:\Apps\a.exe",ExperimentalAction.Proxy,a.Id),Rule(@"D:\Apps\b.exe",ExperimentalAction.Proxy,b.Id),Rule(@"C:\Apps\direct.exe",ExperimentalAction.Direct,null),Rule(@"C:\Apps\block.exe",ExperimentalAction.Block,null),Rule(@"C:\Apps\a.exe",ExperimentalAction.Block,null),Rule(Environment.ProcessPath!,ExperimentalAction.Proxy,a.Id)],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
            if(!Broker.Handle(Request("save",new DailySavePayload(0,configuration)),Owner).Success)throw new Exception("Save refused");
        }
        internal byte[] Request(string op,object payload)=>RoutingStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=Guid.NewGuid(),Operation=op,Payload=JsonSerializer.SerializeToElement(payload,RoutingStore.Json)});
        internal void TraceTransitions(){using var db=new SqliteConnection($"Data Source={database};Pooling=False");db.Open();using var command=db.CreateCommand();command.CommandText="CREATE TABLE test_transitions(body BLOB);CREATE TRIGGER test_state_trace AFTER UPDATE ON daily_state BEGIN INSERT INTO test_transitions VALUES(NEW.body);END";command.ExecuteNonQuery();}
        internal ExperimentalRunState[] Transitions()=>Trace().Select(state=>state.State).ToArray();
        internal DailyRoutingState[] Trace(){using var db=new SqliteConnection($"Data Source={database};Pooling=False");db.Open();using var command=db.CreateCommand();command.CommandText="SELECT body FROM test_transitions";using var rows=command.ExecuteReader();var states=new List<DailyRoutingState>();while(rows.Read())states.Add(RoutingStore.Parse<DailyRoutingState>((byte[])rows[0]));return states.ToArray();}
        internal async Task WaitStopped(){await Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(5));var elapsed=System.Diagnostics.Stopwatch.StartNew();while(Store.Read().State!=ExperimentalRunState.Stopped&&elapsed.Elapsed<TimeSpan.FromSeconds(3))await Task.Delay(10);if(Store.Read().State!=ExperimentalRunState.Stopped)throw new Exception("Stop not confirmed");}
        internal async Task Start(int? duration=null,bool confirm=true){var state=Store.Read();if(!Broker.Handle(Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=state.SavedRevision,DurationSeconds=duration}),Owner).Success)throw new Exception("Start refused");await Broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));if(confirm&&Store.Read().State!=ExperimentalRunState.Running)throw new Exception("Start unconfirmed");}
        internal async Task Apply(DailyConfiguration configuration,bool confirm=true){var before=Store.Read();if(!Broker.Handle(Request("apply",new DailyApplyPayload{RunId=before.RunId!.Value,ExpectedSavedRevision=before.SavedRevision,ExpectedActiveSavedRevision=before.ActiveSavedRevision!.Value,ExpectedPublicationId=before.ActivePublicationId!.Value,Configuration=configuration}),Owner).Success)throw new Exception("Apply refused");await Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));if(confirm&&Store.Read().ApplyPhase!=DailyApplyPhase.Confirmed)throw new Exception("Apply unconfirmed");}
        internal async Task Stop(){var state=Store.Read();if(!Broker.Handle(Request("stop",new ExperimentalStopPayload{RunId=state.RunId!.Value}),Owner).Success)throw new Exception("Stop refused");await Broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));}
        public async ValueTask DisposeAsync(){await Runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));await Broker.ShutdownAsync();unavailableProxy.Dispose();}
    }
    private sealed class Bridge(int port,string owner,Func<int,string,IPEndPoint,AttributedDecision> resolve):IAttributedBridge
    {
        internal int Port=>port;internal string Owner=>owner;internal Func<int,string,IPEndPoint,AttributedDecision> Resolve=>resolve;internal bool Disposed,ThrowDispose;
        internal readonly ConcurrentQueue<DailyRedirectContext> Claims=new();internal readonly ConcurrentQueue<(int Port,DailyRedirectContext Context)> Completed=new();internal readonly SemaphoreSlim Retired=new(0);
        private readonly TaskCompletionSource failure=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Healthy=>!Disposed&&!failure.Task.IsCompleted;public Task Failure=>failure.Task;
        public bool TryClaim(Socket accepted,out DailyRedirectContext? context)=>Claims.TryDequeue(out context);
        public void Complete(int port,DailyRedirectContext context){Completed.Enqueue((port,context));Retired.Release();}
        internal readonly List<ExperimentalDriverPolicy> Policies=[];internal bool ThrowPolicy;internal Action? OnPolicy;internal Exception? PolicyError;
        public void ReplaceProtocolBlocks(ExperimentalDriverPolicy policy){Policies.Add(policy);OnPolicy?.Invoke();if(PolicyError is not null)throw PolicyError;if(ThrowPolicy)throw new IOException("substitute policy failure");}
        internal void Fail()=>failure.TrySetResult();
        public void Dispose(){Disposed=true;if(ThrowDispose)throw new IOException("substitute close failure");}
    }
}
