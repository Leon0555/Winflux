using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;
using Microsoft.Data.Sqlite;

internal static class DailyExpectedPublicationChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"expected-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            foreach(bool confirmed in new[]{true,false})
            using(var f=await Fixture.Start(Path.Combine(root,"natural-apply-terminal-"+confirmed),15,true))
            {
                _=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.Reply("NativeReadback");f.Worker.CandidateReady();await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));var active=f.Fresh();
                if(confirmed){f.Worker.NormalStop=true;await f.Worker.SendStopAsync(active.RunId!.Value);}else f.Worker.FinishUnknown();
                await f.Runtime.Completion.WaitAsync(TimeSpan.FromSeconds(3));var deadline=System.Diagnostics.Stopwatch.StartNew();
                while(deadline.Elapsed<TimeSpan.FromSeconds(3)&&f.Get().State!=(confirmed?ExperimentalRunState.Stopped:ExperimentalRunState.Unknown))await Task.Delay(10);
                var result=f.Fresh();Check(confirmed?result is{State:ExperimentalRunState.Stopped,ApplyPhase:DailyApplyPhase.None,ApplyOperationId:null}:result is{State:ExperimentalRunState.Unknown,ApplyPhase:DailyApplyPhase.Unknown}&&result.ApplyOperationId==active.ApplyOperationId,"original completion clears Apply markers only after confirmed normal cleanup");
                Check(result.RunId==active.RunId&&result.SavedRevision==active.SavedRevision&&RoutingStore.Bytes(result.SavedConfiguration).SequenceEqual(RoutingStore.Bytes(active.SavedConfiguration)),"natural completion preserves saved configuration and run identity");
            }
            using(var f=await Fixture.Start(Path.Combine(root,"twenty-apply-limit"),15,true))
            {
                var prior=f.Worker.Initial;var refusal=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));
                f.Worker.Reply("RejectedUnchanged");await Task.Delay(30);f.Worker.Ready(prior);await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                int sends=f.Worker.Sends;Check(f.Fresh().ApplyPhase==DailyApplyPhase.Rejected&&RoutingStore.Bytes(refusal).SequenceEqual(RoutingStore.Bytes(f.Broker.Handle(f.LastRequest!,Fixture.Owner)))&&f.Worker.Sends==sends,"rejected operation and identical retry keep old active without spending a successful generation");
                for(int applied=1;applied<=20;applied++)
                {
                    Check(f.Apply().Success,"ordinary paired Apply remains accepted through success number "+applied);
                    await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.Reply("NativeReadback");f.Worker.CandidateReady();await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                    Check(f.Fresh().ApplyPhase==DailyApplyPhase.Confirmed&&f.Fresh().NativeRevision==applied+1,"success count advances active native generation exactly once");
                }
                var twentieth=f.Fresh();byte[] saved=RoutingStore.Bytes(twentieth);sends=f.Worker.Sends;
                var denied=f.Apply();Check(!denied.Success&&saved.SequenceEqual(RoutingStore.Bytes(f.Fresh()))&&f.Worker.Sends==sends&&f.Runtime.NativeGateVerified,"21st successful-Apply attempt is refused before saved/active changes or original worker dispatch");
                Check(RoutingStore.Bytes(denied).SequenceEqual(RoutingStore.Bytes(f.Broker.Handle(f.LastRequest!,Fixture.Owner)))&&f.Worker.Sends==sends,"limit refusal replay does not spend quota or dispatch");
                f.Worker.NormalStop=true;Check(f.Broker.Handle(f.Request("stop",new ExperimentalStopPayload{RunId=twentieth.RunId!.Value}),Fixture.Owner).Success,"limit does not prevent ordinary Stop");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                Check(f.Fresh().State==ExperimentalRunState.Stopped,"twentieth-generation run closes through normal Stop");
                Check(f.Broker.Handle(f.Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=f.Fresh().SavedRevision,DurationSeconds=null}),Fixture.Owner).Success,"same broker accepts a fresh run after verified Stop");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                Check(f.Fresh().RunId!=twentieth.RunId&&f.Fresh().NativeRevision==1&&f.Apply().Success,"fresh run resets successful Apply allowance while retaining saved configuration");
                await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.Reply("NativeReadback");f.Worker.CandidateReady();await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                Check(f.Fresh().ApplyPhase==DailyApplyPhase.Confirmed&&f.Fresh().NativeRevision==2,"first Apply of new run confirms normally after previous quota exhaustion");
            }
            foreach(uint? mask in new uint?[]{null,7,15})
            using(var f=await Fixture.Start(Path.Combine(root,"formal-pair-"+mask),mask,true))
            {
                var before=f.Fresh();var response=f.Apply();
                Check(f.Runtime.FormalApplyVerified==(mask==15)&&response.Success==(mask==15),"actual broker admits only exact15 original-worker current-run readiness; legacy or absent proof remains gated");
                if(mask==15)
                {
                    await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.Reply("NativeReadback");f.Worker.CandidateReady();await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                    Check(f.Fresh().ApplyPhase==DailyApplyPhase.Confirmed&&f.Fresh().NativeRevision==2&&f.Runtime.FormalApplyVerified,"formal paired branch joins real coordinator/store reply and ready before independent confirmed readback");
                    f.Worker.Capabilities=7;bool refused=false;try{f.Worker.Ready(f.Worker.CandidateIdentity);}catch(InvalidDataException){refused=true;}
                    Check(refused&&!f.Runtime.FormalApplyVerified&&!f.Runtime.NativeGateVerified,"same-run worker capability downgrade loses health and formal admission");
                }
                else Check(response.Error?.Code=="online_apply_unvalidated"&&f.Worker.Sends==0&&RoutingStore.Bytes(before).SequenceEqual(RoutingStore.Bytes(f.Fresh())),"old pair refusal preserves saved/active bytes and never dispatches private publication");
            }
            using(var f=await Fixture.Start(Path.Combine(root,"invalid-apply")))
            {
                var before=f.Fresh();var draft=f.Draft(1087);var original=RoutingStore.Bytes(before);
                DailyConfiguration[] invalid=[draft with{Upstreams=draft.Upstreams.Select(p=>p with{Port=0}).ToArray()},draft with{Rules=[draft.Rules[0] with{UpstreamId=Guid.NewGuid()}]},draft with{Rules=[draft.Rules[0],draft.Rules[0]]},draft with{Rules=[draft.Rules[0] with{Executable="relative.exe"}]},draft with{Rules=[draft.Rules[0] with{Enabled=false}]}];
                var payload=new DailyApplyPayload{RunId=before.RunId!.Value,ExpectedSavedRevision=before.SavedRevision,ExpectedActiveSavedRevision=before.ActiveSavedRevision!.Value,ExpectedPublicationId=before.ActivePublicationId!.Value,Configuration=draft};
                var requests=invalid.Select(c=>(f.ApplyRequest(before,c),"invalid_request")).ToList();
                requests.Add((f.Request("apply",payload with{ExpectedSavedRevision=2}),"revision_conflict"));
                requests.Add((f.Request("apply",payload with{RunId=Guid.NewGuid()}),"run_conflict"));
                requests.Add((f.Request("apply",new{payload.RunId,payload.ExpectedSavedRevision,payload.ExpectedActiveSavedRevision,payload.ExpectedPublicationId,payload.Configuration,Unexpected=true}),"invalid_request"));
                foreach(var(request,code)in requests)
                {
                    var response=f.Broker.Handle(request,Fixture.Owner);var replay=f.Broker.Handle(request,Fixture.Owner);
                    Check(!response.Success&&response.Error?.Code==code&&response.Payload is null&&DailyRoutingValidation.ValidateResponse(response,response.RequestId).Count==0&&RoutingStore.Bytes(response).SequenceEqual(RoutingStore.Bytes(replay)),"invalid Apply returns a contract-valid explicit rejection and same-request replay, never Accepted");
                    Check(original.SequenceEqual(RoutingStore.Bytes(f.Fresh()))&&original.SequenceEqual(RoutingStore.Bytes(f.Get()))&&f.Worker.Sends==0&&f.Runtime.NativeGateVerified&&draft.Upstreams[0].Port==1087,"validation/preparation/conflict refusal preserves exact saved and active revisions, executable path and healthy original worker");
                }
                f.Worker.NormalStop=true;await f.Broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(3));
                Check(f.Store.Read().State==ExperimentalRunState.Stopped&&f.Worker.Disposed,"invalid requests leave ordinary original Stop and resource disposal available");
            }
            foreach(bool readyFirst in new[]{true,false})
            {
                using var f=await Fixture.Start(Path.Combine(root,"order-"+readyFirst));var original=f.Worker.Initial;
                var response=f.Apply();var command=await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));var replay=f.Broker.Handle(f.LastRequest!,Fixture.Owner);
                Check(response.Success&&RoutingStore.Bytes(response).SequenceEqual(RoutingStore.Bytes(replay))&&f.Worker.Sends==1,"real broker acceptance is persisted/idempotent and dispatches once");
                Check(!f.Runtime.NativeGateVerified&&f.Store.Read().ApplyPhase==DailyApplyPhase.Applying&&f.Store.Read().ActivePublicationId is null,"registration clears health and separates accepted saved from active");
                var accepted=f.Fresh();bool pendingReads=true;
                for(int poll=0;poll<3;poll++){var pending=f.Get();pendingReads&=pending.State==ExperimentalRunState.Unknown&&pending.ApplyPhase==DailyApplyPhase.Applying&&pending.ApplyOperationId==command.Candidate.OperationId&&pending.ActivePublicationId is null;await Task.Delay(10);}
                Check(pendingReads&&RoutingStore.Bytes(accepted).SequenceEqual(RoutingStore.Bytes(f.Fresh()))&&!f.Broker.Pending.IsCompleted,"short public polling preserves Applying and accepted database bytes before either publication proof");
                if(readyFirst)f.Worker.CandidateReady();else f.Worker.Reply("NativeReadback");
                await Task.Delay(30);Check(!f.Broker.Pending.IsCompleted&&!f.Runtime.NativeGateVerified&&f.Store.Read().ActivePublicationId is null,"one half of ready/reply cannot confirm or restore active");
                var half=f.Get();Check(half.State==ExperimentalRunState.Unknown&&half.ApplyPhase==DailyApplyPhase.Applying&&half.ApplyOperationId==command.Candidate.OperationId&&RoutingStore.Bytes(accepted).SequenceEqual(RoutingStore.Bytes(f.Fresh())),"public polling after either single proof neither fabricates active nor poisons CompleteApply CAS");
                f.Worker.Ready(original);Check(!f.Runtime.NativeGateVerified,"late original heartbeat while applying cannot refresh candidate health");
                if(readyFirst)f.Worker.Reply("NativeReadback");else f.Worker.CandidateReady();
                await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));var state=f.Store.Read();
                Check(state.State==ExperimentalRunState.Running&&state.ApplyPhase==DailyApplyPhase.Confirmed&&state.ApplyOperationId==command.Candidate.OperationId&&state.ActivePublicationId==command.Candidate.PublicationId&&state.NativeRevision==2&&state.ActiveSavedRevision==2,"either legal ordering confirms exact registered operation and complete native tuple");
                Check(f.Runtime.NativeGateVerified&&f.Fresh().ActivePublicationId==state.ActivePublicationId&&RoutingStore.Bytes(f.Fresh()).SequenceEqual(RoutingStore.Bytes(state)),"new SQLite connection independently reads complete persisted confirmation");
                f.Worker.Ready(original);Check(f.Runtime.NativeGateVerified&&f.Get().ActivePublicationId==state.ActivePublicationId,"retired old heartbeat does not overwrite or invalidate current publication");
                var guard=new RoutingBroker(Fixture.Owner,f.Store,f.Runtime,true);var saved=RoutingStore.Bytes(f.Store.Read());
                var refusal=guard.Handle(f.ApplyRequest(state,state.SavedConfiguration!),Fixture.Owner);Check(refusal.Error?.Code=="online_apply_unvalidated"&&saved.SequenceEqual(RoutingStore.Bytes(f.Store.Read()))&&f.Worker.Sends==1,"real native adapter formal gate still rejects before prepare/save/dispatch");
                if(!readyFirst){f.Worker.NormalStop=true;await f.Broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(3));Check(f.Fresh().State==ExperimentalRunState.Stopped&&f.Fresh().ActivePublicationId is null&&f.Worker.Disposed,"confirmed second-generation terminal passes original cleanup and persisted Stopped");}
                if(readyFirst)
                {
                    _=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.Reply("NativeReadback");f.Worker.CandidateReady();await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                    Check(f.Fresh().NativeRevision==3&&f.Fresh().ActiveSavedRevision==3&&f.Worker.Sends==2,"same original runtime supports exact next registered generation without revision-one assumption");
                    f.Worker.Ready(original);Check(f.Get().NativeRevision==3,"older retained generation cannot roll back third generation");
                }
            }
            using(var f=await Fixture.Start(Path.Combine(root,"rule-edits")))
            {
                var config=f.Fresh().SavedConfiguration!;var original=config.Rules[0];
                var direct=original with{Id=Guid.NewGuid(),Action=ExperimentalAction.Direct,UpstreamId=null};
                var added=original with{Id=Guid.NewGuid(),Executable=@"C:\Apps\added.exe"};
                var blocked=original with{Action=ExperimentalAction.Block,UpstreamId=null};
                DailyConfiguration[] drafts=[config with{Rules=[direct,original]},config with{Rules=[blocked,direct]},config with{Rules=[blocked with{Enabled=false},added,direct]}];
                foreach(var draft in drafts)
                {
                    var before=f.Fresh();f.Worker.Dispatched=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    Check(f.Broker.Handle(f.ApplyRequest(before,draft),Fixture.Owner).Success,"ordinary Apply accepts rule insertion/action adjustment/disabling on the same run");
                    var command=await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));var r=command.Candidate;
                    var sid=new SecurityIdentifier(Fixture.Owner);byte[] bytes=new byte[sid.BinaryLength];sid.GetBinaryForm(bytes,0);
                    var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
                    var p=new RoutePublication(r.RunId,r.InstanceId,r.PublicationId,r.NativeRevision,r.SavedRevision,r.Configuration,bytes,new(77,88,12345,0),_=>app);
                    var enabled=draft.Rules.Where(rule=>rule.Enabled).ToArray();
                    Check(p.StageBytes.SequenceEqual(r.StageTemplate)&&p.Ordinals.Select(o=>o.RuleId).SequenceEqual(enabled.Select(rule=>rule.Id))&&p.Policy.Rules.Select(rule=>rule.Action).SequenceEqual(enabled.Select(rule=>rule.Action switch{ExperimentalAction.Proxy=>DriverRuleAction.Proxy,ExperimentalAction.Direct=>DriverRuleAction.Direct,_=>DriverRuleAction.Block})),"candidate Stage preserves enabled first-match order and actions without sorting or disabled ordinals");
                    bool nonProxyRefused=false;try{p.Resolve((uint)Array.FindIndex(enabled,rule=>rule.Action!=ExperimentalAction.Proxy));}catch(InvalidDataException){nonProxyRefused=true;}
                    Check(nonProxyRefused&&enabled.Where(rule=>rule.Action==ExperimentalAction.Proxy).All(rule=>p.Resolve((uint)Array.IndexOf(enabled,rule)).RuleId==rule.Id),"relay maps only Proxy ordinals; ordered Direct/Block entries cannot become proxy fallbacks");
                    f.Worker.CandidateReady();f.Worker.Reply("NativeReadback");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));var confirmed=f.Fresh();
                    Check(confirmed.ApplyPhase==DailyApplyPhase.Confirmed&&confirmed.RunId==before.RunId&&confirmed.NativeRevision==before.NativeRevision+1&&RoutingStore.Bytes(confirmed.ActiveConfiguration).SequenceEqual(RoutingStore.Bytes(draft)),"confirmed rule generation independently reads exact order/actions/disabled settings from SQLite");
                }
            }
            using(var f=await Fixture.Start(Path.Combine(root,"draft")))
            {
                _=f.Apply();var command=await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));var accepted=f.Store.Read();
                f.Store.WriteState(accepted with{SavedRevision=3,SavedConfiguration=f.Draft(1082)}); // Controlled newer save, not a new public Save allowance.
                f.Worker.CandidateReady();f.Worker.Reply("NativeReadback");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));var state=f.Fresh();
                Check(state.SavedRevision==3&&state.SavedConfiguration!.Upstreams[0].Port==1082&&state.ActiveSavedRevision==2&&state.ActiveConfiguration!.Upstreams[0].Port==1081&&state.ActivePublicationId==command.Candidate.PublicationId,"transaction merges latest saved draft while confirming candidate's own saved/config identity");
                Check(f.Get().SavedRevision==3&&f.Get().ActiveSavedRevision==2,"independent public read keeps latest saved and active revisions distinct");
            }
            foreach(string outcome in new[]{"Unknown","Pending"})
            {
                using var f=await Fixture.Start(Path.Combine(root,"result-"+outcome));_=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.Reply(outcome);await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.CandidateReady();
                Check(f.Fresh().ApplyPhase==DailyApplyPhase.Unknown&&f.Fresh().ActivePublicationId is null&&!f.Runtime.NativeGateVerified&&f.Worker.Sends==1&&!f.Worker.Disposed,"nonconfirmed reply retains original worker/candidate without ready-driven recovery or replay");
            }
            foreach(bool readyBefore in new[]{false,true})
            {
                using var f=await Fixture.Start(Path.Combine(root,"reject-order-"+readyBefore));var prior=f.Worker.Initial;
                _=f.Apply();var command=await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if(readyBefore)f.Worker.Ready(prior);
                f.Worker.Reply("RejectedUnchanged");await Task.Delay(30);
                Check(!f.Runtime.NativeGateVerified&&!f.Broker.Pending.IsCompleted&&f.Get().ApplyPhase==DailyApplyPhase.Applying,"pre-reply old readiness or refusal alone cannot restore prior health");
                f.Worker.Ready(prior);await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));var state=f.Fresh();
                Check(state.State==ExperimentalRunState.Running&&state.ApplyPhase==DailyApplyPhase.Rejected&&state.ApplyOperationId==command.Candidate.OperationId&&state.SavedRevision==2&&state.ActiveSavedRevision==1&&state.ActivePublicationId==prior.PublicationId&&state.NativeRevision==1&&state.SavedConfiguration!.Upstreams[0].Port==1081&&state.ActiveConfiguration!.Upstreams[0].Port==1080&&f.Runtime.NativeGateVerified,"fresh prior ready after correlated refusal persists Rejected with old active and new saved configuration");
                f.Worker.Ready(prior);Check(f.Get().ApplyPhase==DailyApplyPhase.Rejected&&f.Runtime.NativeGateVerified,"subsequent exact prior heartbeat validates persisted rejected operation");
                if(readyBefore)
                {
                    await Task.Delay(5100);Check(!f.Runtime.NativeGateVerified,"restored old health expires without fresh original heartbeat");
                    Check(f.Get().ActivePublicationId is null,"public read revokes expired rejected publication instead of retaining old active health");
                    try{f.Worker.Ready(prior);}catch(InvalidDataException){}
                    await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));Check(f.Get().ActivePublicationId is null&&!f.Runtime.NativeGateVerified,"late old heartbeat cannot resurrect rejected run after public health loss");
                }
                else
                {
                    _=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.CandidateReady();f.Worker.Reply("NativeReadback");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                    Check(f.Fresh().ApplyPhase==DailyApplyPhase.Confirmed&&f.Fresh().NativeRevision==2&&f.Fresh().ActiveSavedRevision==3,"next operation after rejection publishes a new token at next native revision while saved revision advances independently");
                }
            }
            foreach(string race in new[]{"candidate","stop","stop-after","identity","tuple","receipt","journal","late"})
            {
                using var f=await Fixture.Start(Path.Combine(root,"reject-race-"+race));_=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if(race=="candidate")f.Worker.CandidateReady();
                if(race=="stop"){f.Worker.HoldStop=true;_=f.Broker.Handle(f.Request("stop",new ExperimentalStopPayload{RunId=f.Worker.Initial.RunId}),Fixture.Owner);}
                if(race=="receipt")f.Worker.Result.TrySetResult(DailyWorkerPublication.Reply(f.Worker.Command!,"RejectedUnchanged") with{OperationId=Guid.NewGuid()});
                f.Worker.Reply("RejectedUnchanged");await Task.Delay(30);
                if(race=="stop-after"){f.Worker.HoldStop=true;_=f.Broker.Handle(f.Request("stop",new ExperimentalStopPayload{RunId=f.Worker.Initial.RunId}),Fixture.Owner);}
                if(race=="identity")f.Worker.Held=new(78,88);
                if(race=="journal")f.Store.WriteState(f.Fresh() with{ApplyOperationId=Guid.NewGuid()});
                if(race=="late")await Task.Delay(2100);
                bool refused=false;try{f.Worker.Ready(race=="tuple"?f.Worker.Initial with{ListenerPort=12346}:f.Worker.Initial);}catch(InvalidDataException){refused=true;}
                if(race is "stop" or "stop-after")f.Worker.FinishUnknown();
                await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(4));
                Check(f.Store.Read().ActivePublicationId is null&&!f.Runtime.NativeGateVerified&&(race is not("identity" or "tuple" or "journal")||refused),"rejection cannot restore old active after candidate proof, Stop, wrong worker/tuple/receipt/operation or observation deadline");
            }
            using(var f=await Fixture.Start(Path.Combine(root,"missing-ready")))
            {
                _=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.Reply("NativeReadback");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(4));f.Worker.CandidateReady();
                Check(f.Fresh().ApplyPhase==DailyApplyPhase.Unknown&&!f.Runtime.NativeGateVerified&&!f.Worker.Disposed,"ready deadline is observation-only; late matching ready cannot unquarantine unknown operation");
            }
            foreach(int field in Enumerable.Range(0,6))
            {
                using var f=await Fixture.Start(Path.Combine(root,"wrong-ready-"+field));_=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));var expected=f.Worker.CandidateIdentity;
                var wrong=field switch{0=>expected with{RunId=Guid.NewGuid()},1=>expected with{InstanceId=Guid.NewGuid()},2=>expected with{PublicationId=Guid.NewGuid()},3=>expected with{NativeRevision=3},4=>expected with{SavedRevision=3},_=>expected with{ListenerPort=12346}};
                bool refused=false;try{f.Worker.Ready(wrong);}catch(InvalidDataException){refused=true;}f.Worker.Reply("NativeReadback");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(4));
                Check(refused&&!f.Runtime.NativeGateVerified&&f.Fresh().ActivePublicationId is null,"wrong run/instance/token/revision/saved/listener cannot join expected publication");
            }
            foreach(bool creation in new[]{false,true})
            {
                using var f=await Fixture.Start(Path.Combine(root,"worker-"+creation));_=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));
                f.Worker.Held=creation?new(77,89):new(78,88);bool refused=false;try{f.Worker.CandidateReady();}catch(InvalidDataException){refused=true;}f.Worker.Reply("NativeReadback");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                Check(refused&&!f.Runtime.NativeGateVerified&&f.Fresh().ActivePublicationId is null,"original held worker PID/creation mismatch cannot confirm publication");
            }
            using(var f=await Fixture.Start(Path.Combine(root,"wrong-reply")))
            {
                _=f.Apply();var command=await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.CandidateReady();f.Worker.Result.SetResult(DailyWorkerPublication.Reply(command,"NativeReadback") with{OperationId=Guid.NewGuid()});await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                Check(f.Fresh().ApplyPhase==DailyApplyPhase.Unknown&&!f.Runtime.NativeGateVerified,"wrong correlated receipt cannot confirm matching ready");
            }
            using(var f=await Fixture.Start(Path.Combine(root,"cas")))
            {
                _=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));var changed=f.Store.Read() with{ApplyOperationId=Guid.NewGuid()};f.Store.WriteState(changed);byte[] before=RoutingStore.Bytes(changed);
                bool refused=false;try{f.Worker.CandidateReady();}catch(InvalidDataException){refused=true;}f.Worker.Reply("NativeReadback");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(4));
                Check(refused&&before.SequenceEqual(RoutingStore.Bytes(f.Fresh()))&&f.Get().ActivePublicationId is null,"operation CAS loss rejects candidate and preserves newer database state without stale overwrite");
            }
            using(var f=await Fixture.Start(Path.Combine(root,"journal")))
            {
                f.Worker.SkipJournal=true;_=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));bool refused=false;try{f.Worker.CandidateReady();}catch(InvalidDataException){refused=true;}f.Worker.Reply("NativeReadback");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(4));
                Check(refused&&f.Fresh().ActivePublicationId is null,"ready plus native-looking reply cannot replace missing original Stage/Activate journal");
            }
            using(var f=await Fixture.Start(Path.Combine(root,"stop")))
            {
                _=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.HoldStop=true;
                Check(f.Broker.Handle(f.Request("stop",new ExperimentalStopPayload{RunId=f.Worker.Initial.RunId}),Fixture.Owner).Success,"Stop accepted while original publication reply is pending");
                await Task.Delay(30);Check(!f.Broker.Pending.IsCompleted&&!f.Worker.Disposed&&!f.Runtime.NativeGateVerified,"Stop preserves original pending publication and held worker");
                f.Worker.Reply("Unknown");f.Worker.FinishUnknown();await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                Check(f.Fresh().State==ExperimentalRunState.Unknown&&f.Fresh().ActivePublicationId is null,"unconfirmed publication/worker Stop never becomes Stopped or active");
            }
            using(var f=await Fixture.Start(Path.Combine(root,"stale-time")))
            {
                _=f.Apply();await f.Worker.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));f.Worker.CandidateReady();f.Worker.Reply("NativeReadback");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));
                await Task.Delay(5100);f.Worker.Ready(f.Worker.Initial);Check(!f.Runtime.NativeGateVerified,"retired heartbeat cannot renew expired current readiness lease");
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} EXPECTED PUBLICATION CHECKS PASSED; real broker/runtime/store coordination and substitute original worker, no process/native/SCM/device/WFP/network execution.");
    }
    internal static async Task RunRequestCapacityAsync()
    {
        int passed=0;
        void Check(bool ok,string message)
        {
            if(!ok)throw new Exception("FAILED "+message);
            Console.WriteLine("PASS "+message);
            passed++;
        }
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch"));
        string root=Path.Combine(scratch,"receipts-"+Guid.NewGuid().ToString("N"));
        try
        {
            using var f=await Fixture.Start(root,15,true);
            long Receipts()
            {
                using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=f.Pathname,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
                db.Open();
                using var cmd=db.CreateCommand();
                cmd.CommandText="SELECT COUNT(*) FROM daily_requests";
                return (long)cmd.ExecuteScalar()!;
            }
            ExperimentalResponse Send(byte[] input)=>f.Broker.Handle(input,Fixture.Owner);
            void Reopen()
            {
                f.Store=new RoutingStore(f.Pathname,Fixture.Owner);
                f.Broker=new RoutingBroker(Fixture.Owner,f.Store,f.Runtime);
            }
            async Task WaitFor(ExperimentalRunState state)
            {
                await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(5));
                Check(f.Store.Read().State==state,"confirmed state "+state);
            }
            byte[] Stop()=>f.Request("stop",new ExperimentalStopPayload{RunId=f.Store.Read().RunId!.Value});
            byte[] Start(long revision)=>f.Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=revision,DurationSeconds=null});
            f.Worker.NormalStop=true;
            var oldStop=Stop();
            var oldReply=Send(oldStop);
            Check(oldReply.Success,"initial worker accepts stop");
            await WaitFor(ExperimentalRunState.Stopped);
            var config=f.Store.Read().SavedConfiguration!;
            var conflict=f.Request("save",new DailySavePayload(2,config));
            var refusal=Send(conflict);
            Check(refusal.Error?.Code=="revision_conflict","persisted conflict before capacity boundary");
            var oldSave=f.Request("save",new DailySavePayload(1,config));
            var saved=Send(oldSave);
            Check(saved.Success,"first normal save");
            for(int revision=2;revision<=4092;revision++)
            {
                var updated=config with{Upstreams=[config.Upstreams[0] with{Name="fixture "+revision}]};
                if(!Send(f.Request("save",new DailySavePayload(revision,updated))).Success)throw new Exception("Save failed at "+revision);
            }
            Reopen();
            Check(Receipts()==4095&&f.Store.Read().SavedRevision==4093,"existing v3 database just below old limit");
            var start=Start(4093);
            var accepted=Send(start);
            Check(accepted.Success,"start fills the last legacy slot");
            await WaitFor(ExperimentalRunState.Running);
            Check(Send(f.Request("get_state",new DailyGetStatePayload())).Success&&
                Send(f.Request("get_connections",new DailyGetConnectionsPayload(null,null,20))).Success&&Receipts()==4096,
                "read-only requests do not consume receipts");
            var stop=Stop();
            f.Worker.NormalStop=true;
            var result=Send(stop);
            Check(result.Success,"stop at 4096 reaches the worker instead of failing with "+result.Error?.Code);
            await WaitFor(ExperimentalRunState.Stopped);
            Reopen();
            var state=RoutingStore.Bytes(f.Store.Read());
            foreach(var pair in new[]{(oldStop,oldReply),(conflict,refusal),(oldSave,saved),(start,accepted),(stop,result)})
                Check(RoutingStore.Bytes(Send(pair.Item1)).SequenceEqual(RoutingStore.Bytes(pair.Item2)),"exact replay after reopen, "+RoutingStore.Parse<ExperimentalRequest>(pair.Item1).Operation);
            var different=RoutingStore.Parse<ExperimentalRequest>(oldSave) with{Payload=JsonSerializer.SerializeToElement(new DailySavePayload(4093,config),RoutingStore.Json)};
            Check(Send(RoutingStore.Bytes(different)).Error?.Code=="request_id_conflict","old request id with changed payload cannot execute");
            Check(Receipts()==4097&&state.SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"replays preserve state and do not consume receipts");
            Check(Send(f.Request("save",new DailySavePayload(4093,config))).Success&&Send(Start(4094)).Success,"normal save and fresh start after reopening");
            await WaitFor(ExperimentalRunState.Running);
            var current=f.Store.Read();
            Check(Send(stop).Success&&current.RunId!=RoutingStore.Parse<ExperimentalStopPayload>(Encoding.UTF8.GetBytes(RoutingStore.Parse<ExperimentalRequest>(stop).Payload.GetRawText())).RunId&&
                RoutingStore.Bytes(current).SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"old stop cannot stop a new run");
            f.Worker.NormalStop=true;
            Check(Send(Stop()).Success,"subsequent stop succeeds");
            await WaitFor(ExperimentalRunState.Stopped);
            Console.WriteLine($"ALL {passed} RECEIPT CAPACITY CHECKS PASSED with {Receipts()} actual receipts in {new FileInfo(f.Pathname).Length} bytes, local SQLite, substitute worker, no device or network.");
        }
        finally
        {
            if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
            for(int attempt=0;Directory.Exists(root);attempt++)
            {
                try{Directory.Delete(root,true);break;}
                catch(IOException)when(attempt<39){await Task.Delay(25);}
            }
        }
    }
    internal static async Task RunReclamationAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"reclaim-"+Guid.NewGuid());Directory.CreateDirectory(root);
        SqliteConnection Open(Fixture f){var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=f.Pathname,Pooling=false}.ToString());db.Open();return db;}
        List<object[]> Rows(Fixture f)
        {using var db=Open(f);using var cmd=db.CreateCommand();cmd.CommandText="SELECT * FROM daily_publications ORDER BY rowid";using var rows=cmd.ExecuteReader();var result=new List<object[]>();while(rows.Read()){var values=new object[rows.FieldCount];rows.GetValues(values);result.Add(values);}return result;}
        void Replace(Fixture f,IEnumerable<object[]> values)
        {
            using var db=Open(f);using var tx=db.BeginTransaction();using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="DELETE FROM daily_publications";cmd.ExecuteNonQuery();
            foreach(var row in values){cmd.Parameters.Clear();cmd.CommandText="INSERT INTO daily_publications VALUES($a,$b,$c,$d,$e,$f,$g,$h,$i)";for(int i=0;i<9;i++)cmd.Parameters.AddWithValue("$"+(char)('a'+i),row[i]);cmd.ExecuteNonQuery();}tx.Commit();
        }
        async Task Stop(Fixture f)
        {f.Worker.NormalStop=true;var response=f.Broker.Handle(f.Request("stop",new ExperimentalStopPayload{RunId=f.Store.Read().RunId!.Value}),Fixture.Owner);if(!response.Success)throw new Exception("Stop refused");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));if(f.Store.Read().State!=ExperimentalRunState.Stopped)throw new Exception("Stop not confirmed");}
        async Task<byte[]> Start(Fixture f)
        {byte[] request=f.Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=f.Store.Read().SavedRevision,DurationSeconds=null});var response=f.Broker.Handle(request,Fixture.Owner);if(!response.Success)throw new Exception("Start refused: "+response.Error?.Code+" state="+f.Store.Read().ReasonCode);await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));if(f.Store.Read().State!=ExperimentalRunState.Running)throw new Exception("Start not running");return request;}
        try
        {
            using(var f=await Fixture.Start(Path.Combine(root,"rotation"),15,true))
            {
                byte[] configuration=RoutingStore.Bytes(f.Store.Read().SavedConfiguration);var history=new Queue<object[]>();byte[]? lastStart=null;bool bounded=true;
                for(int run=0;run<270;run++)
                {
                    var rows=Rows(f);bounded&=rows.Count==1&&RoutingStore.Bytes(f.Store.Read().SavedConfiguration).SequenceEqual(configuration);history.Enqueue(rows.Single());if(history.Count>256)history.Dequeue();
                    await Stop(f);if(run<269)lastStart=await Start(f);
                }
                Check(bounded&&history.Count==256,"270 ordinary confirmed Start/Stop runs keep one publication and preserve nonempty saved configuration");
                // Recreate an old-format journal from actual earlier accepted runs, not invented Start receipts.
                Replace(f,history);Check(Rows(f).Count==256,"old database fixture contains 256 genuinely prepared ordered historical runs");
                var stopped=f.Store.Read();byte[] original=RoutingStore.Bytes(stopped);Guid duplicate=RoutingStore.Parse<ExperimentalRequest>(lastStart!).RequestId,newRun=Guid.NewGuid();
                var priorRequest=RoutingStore.Parse<ExperimentalRequest>(lastStart!);string fingerprint=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(priorRequest.Operation+"\n"+priorRequest.Payload.GetRawText())));byte[] priorReceipt=RoutingStore.Bytes(f.Store.Lookup(duplicate,fingerprint)!);
                bool rolledBack=false;
                try{f.Store.Commit(duplicate,"duplicate",new(){Version=new(3,0),RequestId=duplicate,Success=true,Payload=JsonSerializer.SerializeToElement(new ExperimentalAccepted(newRun),RoutingStore.Json)},stopped with{State=ExperimentalRunState.Starting,RunId=newRun},previous:stopped);}catch(SqliteException){rolledBack=true;}
                Check(rolledBack&&Rows(f).Count==256&&original.SequenceEqual(RoutingStore.Bytes(f.Store.Read())),"failure after reclaim rolls back deletes and accepted-Start state in the original transaction");
                bool cas=false;try{f.Store.Commit(Guid.NewGuid(),"stale",new(){Version=new(3,0),RequestId=Guid.NewGuid(),Success=false},stopped with{State=ExperimentalRunState.Starting,RunId=newRun},previous:stopped with{ReasonCode="stale"});}catch(ExperimentalBrokerException){cas=true;}
                Check(cas&&Rows(f).Count==256,"stale state CAS cannot reclaim any publication");
                var request=await Start(f);var running=f.Store.Read();Check(Rows(f).Count==1&&running.RunId!=stopped.RunId&&configuration.SequenceEqual(RoutingStore.Bytes(running.SavedConfiguration)),"next actual Start reclaims the proved legacy chain before full-table PrepareStart without losing configuration");
                var replay=f.Broker.Handle(request,Fixture.Owner);Check(replay.Success&&Rows(f).Count==1&&running.RunId==f.Store.Read().RunId,"accepted Start replay does not create another run or repeat cleanup");
                _=new RoutingStore(f.Pathname,Fixture.Owner).Read();_ = new RoutingBroker(Fixture.Owner,f.Store,f.Runtime,true);
                Check(Rows(f).Count==1&&running.RunId==f.Store.Read().RunId,"reopening a window/store or attaching broker leaves the current run publication intact");
                Check(priorReceipt.SequenceEqual(RoutingStore.Bytes(f.Store.Lookup(duplicate,fingerprint)!)),"historical request idempotency receipt remains exact after publication reclamation");
            }
            foreach(string gap in new[]{"no-intent","no-receipt","noncontiguous"})
            using(var f=await Fixture.Start(Path.Combine(root,gap),15,true))
            {
                var original=Rows(f).Single();var foreign=original.ToArray();Guid token=Guid.NewGuid(),run=Guid.NewGuid();foreign[0]=token.ToString("D");foreign[1]=run.ToString("D");
                byte[] template=((byte[])foreign[6]).ToArray();DailyDriverWire.TokenBytes(token).CopyTo(template,33176);foreign[6]=template;
                byte[] stage=((byte[])foreign[7]).ToArray();DailyDriverWire.TokenBytes(token).CopyTo(stage,33176);foreign[7]=stage;
                if(gap=="no-intent")foreign[7]=DBNull.Value;
                if(gap!="no-receipt")
                {Guid id=Guid.NewGuid();var state=f.Store.Read();f.Store.Commit(id,"stop-shaped",new(){Version=new(3,0),RequestId=id,Success=true,Payload=JsonSerializer.SerializeToElement(new ExperimentalAccepted(run),RoutingStore.Json)},state,previous:state);}
                var values=new List<object[]>{foreign,original};
                if(gap=="noncontiguous"){var tail=foreign.ToArray();tail[0]=Guid.NewGuid().ToString("D");values.Add(tail);}
                Replace(f,values);await Stop(f);await Start(f);
                Check(Rows(f).Any(r=>(string)r[1]==run.ToString("D"))&&Rows(f).Count==values.Count,"missing actual start intent, absent receipt or noncontiguous chain preserves foreign run: "+gap);
                var live=f.Store.Read();int count=Rows(f).Count;
                var unknown=live with{State=ExperimentalRunState.Unknown,ActiveConfiguration=null,ActivePublicationId=null,ActiveSavedRevision=null,NativeRevision=null,ApplyPhase=DailyApplyPhase.None,ApplyOperationId=null,ReasonCode="fixture_unknown"};f.Store.WriteState(unknown);
                var guard=new RoutingBroker(Fixture.Owner,f.Store,f.Runtime,true);var denied=guard.Handle(f.Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=unknown.SavedRevision,DurationSeconds=null}),Fixture.Owner);
                Check(!denied.Success&&Rows(f).Count==count&&RoutingStore.Bytes(f.Store.Read().SavedConfiguration).SequenceEqual(RoutingStore.Bytes(live.SavedConfiguration)),"Unknown refuses Start and preserves all publication evidence and configuration");
            }
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();for(int attempt=0;;attempt++){try{Directory.Delete(root,true);break;}catch(IOException)when(attempt<39){await Task.Delay(25);}}}
        Console.WriteLine($"ALL {passed} PUBLICATION RECLAMATION CHECKS PASSED; real broker/store transactions, substitute original worker/lifecycle, project-local SQLite only; no device/SCM/network.");
    }
    private sealed class Fixture:IDisposable
    {
        internal const string Owner="S-1-5-21-101-202-303-1001";internal RoutingStore Store=null!;internal string Pathname="";internal WorkerRoutingRuntime Runtime=null!;internal RoutingBroker Broker=null!;internal Worker Worker=null!;internal byte[]? LastRequest;
        internal static async Task<Fixture> Start(string folder,uint? capabilities=null,bool production=false)
        {
            Directory.CreateDirectory(folder);var f=new Fixture{Pathname=Path.Combine(folder,"experiment.db")};f.Store=RoutingStore.CreateOffline(f.Pathname,Owner);
            var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="original",Kind=ExperimentalProxyKind.Socks5,Ipv4="192.0.2.5",Port=1080};
            var config=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
            f.Store.WriteState(f.Store.Read() with{SavedRevision=1,SavedConfiguration=config});
            var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
            var sid=new SecurityIdentifier(Owner);byte[] bytes=new byte[sid.BinaryLength];sid.GetBinaryForm(bytes,0);
            f.Runtime=new(new Lifecycle(),(start,observe,_)=>
            {
                var p=new RoutePublication(start.RunId,start.InstanceId,Guid.NewGuid(),1,start.SavedRevision,start.Configuration,bytes,new(77,88,12345,0),_=>app);f.Store.PrepareStart(p);Journal(f.Store,p);
                f.Worker=new(f.Store,p,observe){Capabilities=capabilities};return Task.FromResult<IBrokerWorker>(f.Worker);
            },f.Store.VerifyReady,()=>{},()=>new(50,100),f.Store.VerifyTerminal,publications:new(f.Store,Owner,_=>app));
            f.Broker=new(Owner,f.Store,production?f.Runtime:new ControlledAdapter(f.Runtime));
            var result=f.Broker.Handle(f.Request("start",new ExperimentalStartPayload{ExpectedSavedRevision=1,DurationSeconds=null}),Owner);if(!result.Success)throw new Exception("start");await f.Broker.Pending.WaitAsync(TimeSpan.FromSeconds(3));return f;
        }
        internal byte[] Request(string op,object value)=>RoutingStore.Bytes(new ExperimentalRequest{Version=new(3,0),RequestId=Guid.NewGuid(),Operation=op,Payload=JsonSerializer.SerializeToElement(value,RoutingStore.Json)});
        internal DailyConfiguration Draft(int port)=>(Store.Read().SavedConfiguration!) with{Upstreams=Store.Read().SavedConfiguration!.Upstreams.Select(p=>p with{Port=port}).ToArray()};
        internal byte[] ApplyRequest(DailyRoutingState state,DailyConfiguration config)=>Request("apply",new DailyApplyPayload{RunId=state.RunId!.Value,ExpectedSavedRevision=state.SavedRevision,ExpectedActiveSavedRevision=state.ActiveSavedRevision!.Value,ExpectedPublicationId=state.ActivePublicationId!.Value,Configuration=config});
        internal ExperimentalResponse Apply(){Worker.Dispatched=new(TaskCreationOptions.RunContinuationsAsynchronously);LastRequest=ApplyRequest(Store.Read(),Draft(1081));return Broker.Handle(LastRequest,Owner);}
        internal DailyRoutingState Get()=>RoutingStore.Parse<DailyRoutingState>(Encoding.UTF8.GetBytes(Broker.Handle(Request("get_state",new{}),Owner).Payload!.Value.GetRawText()));
        internal DailyRoutingState Fresh()=>new RoutingStore(Pathname,Owner).Read();
        public void Dispose(){Worker.Result.TrySetResult(Worker.Command is{} c?DailyWorkerPublication.Reply(c,"Unknown"):null!);Worker.FinishUnknown();}
    }
    // Test-only IDailyRunRuntime substitute: no production flag or CLI can select this adapter.
    internal sealed class ControlledAdapter(WorkerRoutingRuntime original):IRunRuntime
    {
        public bool NativeGateVerified=>original.NativeGateVerified;public bool IsNativeLinked=>false;public Task<bool> Completion=>original.Completion;
        public Task<DailyRuntimeIdentity> StartAsync(Guid run,long saved,DailyConfiguration c,int? duration)=>original.StartAsync(run,saved,c,duration);
        public Task<bool> VerifyStoppedAsync()=>original.VerifyStoppedAsync();public Task<bool> StopAsync()=>original.StopAsync();
        public RoutePublication Prepare(DailyConfiguration c,DailyRoutingState s,long r)=>original.Prepare(c,s,r);
        public Task<PublishOutcome> PublishAsync(RoutePublication p,DailyRoutingState s,Func<bool> stop)=>original.PublishAsync(p,s,stop);
        public void AbandonPrepared(RoutePublication p)=>original.AbandonPrepared(p);
    }
    private static void Journal(RoutingStore store,RoutePublication p)
    {var stage=new DriverRequest(DriverCommand.Stage,1,p.NativeRevision-1,p.NativeRevision,p.Policy,p.Token);store.Journal(p.Token,stage,DailyDriverWire.Encode(stage));var activate=new DriverRequest(DriverCommand.Activate,2,p.NativeRevision-1,p.NativeRevision);store.Journal(p.Token,activate,DailyDriverWire.Encode(activate));}
    private sealed class Worker(RoutingStore store,RoutePublication initial,Action<BrokerWorkerObservation> observe):IBrokerWorker,IDailyPublicationWorker
    {
        internal uint? Capabilities;
        internal DailyRuntimeIdentity Initial=>new(initial.RunId,initial.InstanceId,initial.Token,initial.SavedRevision,1,12345);
        internal DailyPublishCommand? Command;internal int Sends;internal bool Disposed,SkipJournal,HoldStop,NormalStop;internal ExperimentalHostProcessIdentity Held=new(77,88);private bool confirmed;
        internal TaskCompletionSource<DailyPublishCommand> Dispatched=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<DailyPublishReply> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource first=new(TaskCreationOptions.RunContinuationsAsynchronously),exit=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ExperimentalHostProcessIdentity OriginalIdentity=>Held;public Task FirstObservation=>first.Task;public Task Completion=>exit.Task;public bool ConfirmedNormalExit=>confirmed;
        internal DailyRuntimeIdentity CandidateIdentity=>new(Command!.Candidate.RunId,Command.Candidate.InstanceId,Command.Candidate.PublicationId,Command.Candidate.SavedRevision,(long)Command.Candidate.NativeRevision,12345);
        internal void Ready(DailyRuntimeIdentity p)=>observe(new("ready",p.RunId,p.NativeRevision,true,false,false,false,null,new(p.InstanceId,p.PublicationId,p.SavedRevision,p.ListenerPort,Capabilities)));
        internal void CandidateReady()=>Ready(CandidateIdentity);
        public Task AuthorizeStartAsync(Guid run,CancellationToken stop){Ready(Initial);first.TrySetResult();return Task.CompletedTask;}
        public Task<DailyPublishReply> SendPublicationAsync(byte[] body,TimeSpan limit)
        {
            Command=DailyWorkerPublication.ParseCommand(body);store.VerifyPrepared(Command.Candidate);Sends++;Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
            if(!SkipJournal)
            {
                var r=Command.Candidate;var sid=new SecurityIdentifier(Fixture.Owner);byte[] bytes=new byte[sid.BinaryLength];sid.GetBinaryForm(bytes,0);var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
                var p=new RoutePublication(r.RunId,r.InstanceId,r.PublicationId,r.NativeRevision,r.SavedRevision,r.Configuration,bytes,new(77,88,12345,0),_=>app);Journal(store,p);
            }
            Dispatched.TrySetResult(Command);return Result.Task;
        }
        internal void Reply(string outcome)=>Result.TrySetResult(DailyWorkerPublication.Reply(Command!,outcome));
        public Task SendStopAsync(Guid run)
        {
            if(!HoldStop&&NormalStop)
            {
                var p=Command is null?Initial:CandidateIdentity;observe(new("terminal",p.RunId,p.NativeRevision,false,true,true,false,null,new(p.InstanceId,p.PublicationId,p.SavedRevision,p.ListenerPort,Capabilities)));confirmed=true;exit.TrySetResult();
            }
            else if(!HoldStop)FinishUnknown();return Task.CompletedTask;
        }
        internal void FinishUnknown(){if(exit.Task.IsCompleted)return;try{observe(new("unknown",initial.RunId,null,false,false,true,true));}catch{}exit.TrySetResult();}
        public ValueTask DisposeAsync(){Disposed=true;return ValueTask.CompletedTask;}
    }
    private sealed class Lifecycle:IBrokerRuntime
    {public Task<bool> HasUnknownExistingObjectsAsync()=>Task.FromResult(false);public Task LoadFreshDriverAsync()=>Task.CompletedTask;public Task UnloadOwnedDriverAsync()=>Task.CompletedTask;public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart s,Action<BrokerWorkerObservation> o,CancellationToken c)=>throw new NotSupportedException();}
}
