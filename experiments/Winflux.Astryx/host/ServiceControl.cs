using System.Globalization;
using AppRoute.Contracts;
using AppRoute.Desktop;
using Command=ServiceEditor.Command;
using Result=ServiceEditor.Result;

// A receipt identifies the request. Only a subsequent status read can prove the outcome.
internal sealed class ServiceControl(DailyClient client,AppPathUpdates? paths=null,PendingLogins? pending=null)
{
    internal Task<DailyRoutingState> Read()=>client.Send<DailyRoutingState>(DailyRoutingProtocol.GetState,new DailyGetStatePayload());

    internal static bool CanStop(DailyRoutingState s)=>s.RunId.HasValue&&s.State is not
        (ExperimentalRunState.Idle or ExperimentalRunState.Stopped or ExperimentalRunState.Unavailable);
    internal static bool CanStart(DailyRoutingState s)=>s.State is ExperimentalRunState.Idle or ExperimentalRunState.Stopped
        &&s.SavedRevision>0&&s.SavedConfiguration?.Rules.Any(r=>r.Enabled)==true;

    static Result Reply(string status,DailyRoutingState s,Guid? op=null)=>new(status,view:ServiceSnapshot.Project(s,null),operation:op);
    internal async Task<Result> Execute(Command cmd){
        if(cmd.requestId==Guid.Empty)return new("invalid");
        if(cmd.op=="daily.clear"){
            if(cmd.epoch is not Guid epoch||epoch==Guid.Empty||
               !long.TryParse(cmd.through,NumberStyles.None,CultureInfo.InvariantCulture,out var through)||through<1)
                return new("invalid");
            try{
                var result=await client.Send<DailyClearConnectionsResult>(DailyRoutingProtocol.ClearConnections,
                    new DailyClearConnectionsPayload(epoch,through));
                return new(result.Epoch==epoch&&result.ThroughSequence==through?"cleared":"uncertain");
            }catch(Exception){return new("uncertain");}
        }
        if(cmd.op is not ("daily.start" or "daily.stop" or "daily.apply")||
            !long.TryParse(cmd.revision,NumberStyles.None,CultureInfo.InvariantCulture,out var revision))return new("invalid");
        try{
            var before=await Read();
            Guid run;
            Guid? op=null;
            DailyConfiguration? next=null;
            if(cmd.op=="daily.stop"){
                // Stopping depends only on the observed run, never on an editor or a saved revision.
                if(!CanStop(before)||cmd.runId!=before.RunId)return Reply("conflict",before);
                run=before.RunId!.Value;
                var receipt=await client.Send<ExperimentalAccepted>(DailyRoutingProtocol.Stop,new ExperimentalStopPayload{RunId=run});
                if(receipt.RunId!=run)return new("uncertain");
            }else if(cmd.op=="daily.start"){
                if(!CanStart(before)||revision!=before.SavedRevision||cmd.runId!=before.RunId)return Reply("conflict",before);
                // Re-resolve against the service's own saved rules, including tray and automatic starts.
                var saved=before.SavedConfiguration!;
                var plan=(paths??new AppPathUpdates()).Scan(saved,preview:false);
                if(saved.Rules.Any(r=>r.Enabled&&plan.missing.Contains(r.Id.ToString())))return Reply("startPath",before);
                if(plan.updates.Length!=0){
                    var updated=plan.Replace(saved);
                    if(DailyRoutingValidation.Validate(updated).Count!=0)return Reply("startPath",before);
                    var expected=checked(revision+1);
                    var result=await client.Send<ExperimentalSaveResult>(DailyRoutingProtocol.Save,new DailySavePayload(revision,updated));
                    if(result.SavedRevision!=expected)return new("uncertain");
                    before=await Read();
                    if(!CanStart(before)||before.SavedRevision!=expected||before.RunId!=cmd.runId||
                       !ServiceEditor.Same(before.SavedConfiguration,updated))return Reply("conflict",before);
                    revision=expected;
                }
                var receipt=await client.Send<ExperimentalAccepted>(DailyRoutingProtocol.Start,
                    new ExperimentalStartPayload{ExpectedSavedRevision=revision,DurationSeconds=null});
                run=receipt.RunId;
            }else{
                if(before.State!=ExperimentalRunState.Running||before.RunId is not Guid activeRun||
                   activeRun!=cmd.runId||before.ActivePublicationId is not Guid publication||publication!=cmd.publication||
                   before.ActiveSavedRevision is not long active||active.ToString(CultureInfo.InvariantCulture)!=cmd.activeRevision||
                   before.SavedRevision!=revision||before.ApplyPhase is DailyApplyPhase.Applying or DailyApplyPhase.Unknown)
                    return Reply("conflict",before);
                if(before.NativeRevision>=21)return Reply("limit",before);
                if(cmd.config==null||before.SavedConfiguration==null)return Reply("invalid",before);
                try{next=ServiceEditor.ConvertDraft(cmd.config,before.SavedConfiguration.Acknowledge,false,before,pending);}
                catch(Exception){return Reply("invalid",before);}
                if(cmd.pathUpdates is {Length:>0} moves){
                    // The application may have upgraded again while the preview was on screen.
                    var fresh=(paths??new AppPathUpdates()).Scan(before.ActiveConfiguration,preview:false);
                    if(before.SavedRevision!=active||moves.Any(m=>!fresh.updates.Contains(m)||
                       !next.Rules.Any(r=>r.Id.ToString()==m.id&&r.Executable==m.to))||
                       fresh.updates.Any(m=>next.Rules.Any(r=>r.Id.ToString()==m.id&&r.Executable==m.from)))
                        return Reply("pathChanged",before);
                }
                run=activeRun;
                var receipt=await client.Send<DailyApplyAccepted>(DailyRoutingProtocol.Apply,new DailyApplyPayload{
                    RunId=run,ExpectedSavedRevision=revision,ExpectedActiveSavedRevision=active,ExpectedPublicationId=publication,Configuration=next
                });
                if(receipt.RunId!=run||receipt.SavedRevision!=checked(revision+1))return new("uncertain");
                op=receipt.OperationId;
            }
            // Retry the read only. Never issue a second command on timeout.
            var started=Environment.TickCount64;
            foreach(var delay in new[]{0,180,350,650,1100,1500}){
                if(Environment.TickCount64-started>4500)break;
                if(delay!=0)await Task.Delay(delay);
                DailyRoutingState s;
                try{s=await Read();}catch(Exception){continue;}
                if(s.RunId!=run)return Reply("conflict",s);
                if(cmd.op=="daily.stop"){
                    if(s.State==ExperimentalRunState.Stopped)return Reply("stopped",s);
                }else if(cmd.op=="daily.start"){
                    if(s.State==ExperimentalRunState.Running&&s.ActiveSavedRevision==revision&&
                       ServiceEditor.Same(s.ActiveConfiguration,before.SavedConfiguration!))return Reply("started",s);
                    if(s.State==ExperimentalRunState.Stopped)return Reply("failed",s);
                }else{
                    if(s.ApplyOperationId!=op||s.SavedRevision!=revision+1)return Reply("conflict",s);
                    if(s.State==ExperimentalRunState.Running&&s.ApplyPhase==DailyApplyPhase.Rejected&&
                       s.ActivePublicationId==before.ActivePublicationId&&s.ActiveSavedRevision==before.ActiveSavedRevision)
                        return Reply("rejected",s,op);
                    if(s.State==ExperimentalRunState.Running&&s.ApplyPhase==DailyApplyPhase.Confirmed&&
                       s.ActiveSavedRevision==s.SavedRevision&&s.ActivePublicationId!=before.ActivePublicationId&&
                       ServiceEditor.Same(s.ActiveConfiguration,next!))return Reply("applied",s,op);
                }
            }
            return new("uncertain",operation:op);
        }catch(DailyServiceException ex){
            return new(ex.Code switch{"run_conflict" or "revision_conflict"=>"conflict",
                "application_path_unavailable" when cmd.op=="daily.start"=>"startPath",
                "application_path_unavailable" when cmd.op=="daily.apply"=>"applyPath",
                "owner_check_failed" when cmd.op=="daily.start"=>"ownerCheck",
                "credential_unavailable"=>"credentialUnavailable","empty_policy_unsupported"=>"empty","online_apply_unvalidated"=>"unsupported",_=>"refused"});
        }catch(Exception){return new("uncertain");}
    }
}
