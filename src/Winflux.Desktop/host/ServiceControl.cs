using System.Globalization;
using System.IO;
using AppRoute.Contracts;
using AppRoute.Desktop;
using Command = ServiceEditor.Command;
using Result = ServiceEditor.Result;

// A receipt identifies the request. Only a subsequent status read can prove the outcome.
internal sealed class ServiceControl(RoutingClient client, AppPathUpdates? paths = null, PendingLogins? pending = null)
{
    internal Task<DailyRoutingState> Read() => client.Send<DailyRoutingState>(DailyRoutingProtocol.GetState, new DailyGetStatePayload());
    // Use the active service configuration, never a draft from the renderer. Execute
    // rechecks the run, revision, publication and registration before dispatch.
    (Guid? run, long revision, Guid? publication)? paused;
    internal async Task<Result?> FollowApps(Func<Task<bool>> ready)
    {
        var state = await Read();
        if (state.State is ExperimentalRunState.Stopped or ExperimentalRunState.Idle)
            return Reply("stopped", state);
        var key = (state.RunId, state.SavedRevision, state.ActivePublicationId);
        if (key == paused || state.State != ExperimentalRunState.Running || state.ActiveConfiguration is not { } config ||
            state.SavedRevision != state.ActiveSavedRevision || state.ApplyPhase is not (DailyApplyPhase.None or DailyApplyPhase.Confirmed) ||
            state.ReasonCode is "daily_stop_requested" or "daily_stop_unverified")
            return null;
        var detector = paths ?? new AppPathUpdates();
        var plan = detector.Scan(config);
        if (config.Rules.Any(r => r.Enabled && plan.missing.Contains(r.Id.ToString())))
            return Reply("missing", state);
        var next = detector.WithHelpers(plan.Replace(config));
        if (ServiceEditor.Same(config, next))
            return null;
        if (!await ready())
            return null;
        var view = ServiceSnapshot.Project(state, null);
        var result = await ExecuteCore(new("daily.apply", Guid.NewGuid(), view.revision,
            runId: view.runId, activeRevision: view.activeRevision, publication: view.publication), next, ready);
        if (result.status is "deferred" or "pathChanged" or "conflict")
            return null;
        // Never resubmit an unconfirmed command on the next timer tick.
        if (result.status != "applied")
            paused = key;
        return result;
    }

    internal static bool CanStop(DailyRoutingState s) => s.RunId.HasValue && s.State is not
        (ExperimentalRunState.Idle or ExperimentalRunState.Stopped or ExperimentalRunState.Unavailable);
    internal static bool CanStart(DailyRoutingState s) => s.State is ExperimentalRunState.Idle or ExperimentalRunState.Stopped
        && s.SavedRevision > 0 && s.SavedConfiguration?.Rules.Any(r => r.Enabled) == true;

    // A plain Exit must never stop a run that started after the menu opened.
    internal async Task<bool> ConfirmStoppedForExit(Guid? menuRun)
    {
        if (menuRun is Guid run)
        {
            var result = await Execute(new("daily.stop", Guid.NewGuid(), "0", runId: run));
            return result.status == "stopped" ||
                result is { status: "conflict", view.state: "Stopped" } && result.view.runId == run;
        }
        try
        {
            return (await Read()).State is ExperimentalRunState.Idle or ExperimentalRunState.Stopped;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static Result Reply(string status, DailyRoutingState s, Guid? op = null) => new(status, view: ServiceSnapshot.Project(s, null), operation: op);
    // Only called after the service has confirmed the exact configuration. Do not
    // send directories, proxy endpoints or account information to a notification.
    static string? Notice(DailyConfiguration? previous, DailyConfiguration? current)
    {
        if (previous == null || current == null)
            return null;
        var old = previous.Rules.ToDictionary(r => r.Id);
        var owners = new HashSet<Guid>();
        int changed = 0, added = 0;
        foreach (var rule in current.Rules)
        {
            if (old.TryGetValue(rule.Id, out var prior))
            {
                if (rule.Executable == prior.Executable)
                    continue;
                changed++;
            }
            else if (rule.FollowRuleId != null)
                added++;
            else
                continue;
            owners.Add(rule.FollowRuleId ?? rule.Id);
        }
        if (owners.Count == 0)
            return null;
        var name = Path.GetFileName(current.Rules.First(r => owners.Contains(r.Id)).Executable);
        if (name.Length > 36 || name.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            name = "应用规则";
        var parts = new List<string>();
        if (changed > 0)
            parts.Add($"已更新 {changed} 个程序路径");
        if (added > 0)
            parts.Add($"新增 {added} 个助手");
        return (owners.Count > 1 ? name + " 等" : name) + " · " + string.Join("，", parts) + "。";
    }
    internal Task<Result> Execute(Command cmd) => ExecuteCore(cmd, null);
    async Task<Result> ExecuteCore(Command cmd, DailyConfiguration? automatic, Func<Task<bool>>? ready = null)
    {
        if (cmd.requestId == Guid.Empty)
            return new("invalid");
        if (cmd.op == "daily.clear")
        {
            if (cmd.epoch is not Guid epoch || epoch == Guid.Empty ||
               !long.TryParse(cmd.through, NumberStyles.None, CultureInfo.InvariantCulture, out var through) || through < 1)
                return new("invalid");
            try
            {
                var result = await client.Send<DailyClearConnectionsResult>(DailyRoutingProtocol.ClearConnections,
                    new DailyClearConnectionsPayload(epoch, through));
                return new(result.Epoch == epoch && result.ThroughSequence == through ? "cleared" : "uncertain");
            }
            catch (Exception)
            {
                return new("uncertain");
            }
        }
        if (cmd.op is not ("daily.start" or "daily.stop" or "daily.apply") ||
            !long.TryParse(cmd.revision, NumberStyles.None, CultureInfo.InvariantCulture, out var revision))
            return new("invalid");
        try
        {
            var before = await Read();
            Guid run;
            Guid? op = null;
            DailyConfiguration? next = null;
            DailyConfiguration? original = automatic != null ? before.ActiveConfiguration : null;
            if (cmd.op == "daily.stop")
            {
                // Stopping depends only on the observed run, never on an editor or a saved revision.
                if (!CanStop(before) || cmd.runId != before.RunId)
                    return Reply("conflict", before);
                run = before.RunId!.Value;
                var receipt = await client.Send<ExperimentalAccepted>(DailyRoutingProtocol.Stop, new ExperimentalStopPayload { RunId = run });
                if (receipt.RunId != run)
                    return new("uncertain");
            }
            else if (cmd.op == "daily.start")
            {
                if (!CanStart(before) || revision != before.SavedRevision || cmd.runId != before.RunId)
                    return Reply("conflict", before);
                // Re-resolve against the service's own saved rules, including tray and automatic starts.
                var saved = before.SavedConfiguration!;
                var detector = paths ?? new AppPathUpdates();
                var plan = detector.Scan(saved, preview: false);
                if (saved.Rules.Any(r => r.Enabled && plan.missing.Contains(r.Id.ToString())))
                    return Reply("startPath", before);
                var updated = detector.WithHelpers(plan.Replace(saved));
                if (!ServiceEditor.Same(saved, updated))
                {
                    original = saved;
                    if (DailyRoutingValidation.Validate(updated).Count != 0)
                        return Reply("startPath", before);
                    var expected = checked(revision + 1);
                    var result = await client.Send<ExperimentalSaveResult>(DailyRoutingProtocol.Save, new DailySavePayload(revision, updated));
                    if (result.SavedRevision != expected)
                        return new("uncertain");
                    before = await Read();
                    if (!CanStart(before) || before.SavedRevision != expected || before.RunId != cmd.runId ||
                       !ServiceEditor.Same(before.SavedConfiguration, updated))
                        return Reply("conflict", before);
                    revision = expected;
                }
                var receipt = await client.Send<ExperimentalAccepted>(DailyRoutingProtocol.Start,
                    new ExperimentalStartPayload { ExpectedSavedRevision = revision, DurationSeconds = null });
                run = receipt.RunId;
            }
            else
            {
                if (before.State != ExperimentalRunState.Running || before.RunId is not Guid activeRun ||
                   activeRun != cmd.runId || before.ActivePublicationId is not Guid publication || publication != cmd.publication ||
                   before.ActiveSavedRevision is not long active || active.ToString(CultureInfo.InvariantCulture) != cmd.activeRevision ||
                   before.SavedRevision != revision || before.ApplyPhase is DailyApplyPhase.Applying or DailyApplyPhase.Unknown)
                    return Reply("conflict", before);
                if (before.NativeRevision >= 21)
                    return Reply("limit", before);
                if (automatic != null)
                {
                    if (before.SavedRevision != active || before.ActiveConfiguration is not { } config ||
                       before.ApplyPhase is not (DailyApplyPhase.None or DailyApplyPhase.Confirmed) ||
                       before.ReasonCode is "daily_stop_requested" or "daily_stop_unverified")
                        return Reply("conflict", before);
                    var detector = paths ?? new AppPathUpdates();
                    var fresh = detector.Scan(config);
                    if (config.Rules.Any(r => r.Enabled && fresh.missing.Contains(r.Id.ToString())))
                        return Reply("missing", before);
                    next = detector.WithHelpers(fresh.Replace(config), automatic);
                    if (!ServiceEditor.Same(automatic, next))
                        return Reply("pathChanged", before);
                    if (ready == null || !await ready())
                        return new("deferred");
                }
                else
                {
                    if (cmd.config == null || before.SavedConfiguration == null)
                        return Reply("invalid", before);
                    try
                    {
                        next = ServiceEditor.ConvertDraft(cmd.config, before.SavedConfiguration.Acknowledge, false, before, pending);
                    }
                    catch (Exception)
                    {
                        return Reply("invalid", before);
                    }
                }
                if (cmd.pathUpdates is { Length: > 0 } moves)
                {
                    // The application may have upgraded again while the preview was on screen.
                    var fresh = (paths ?? new AppPathUpdates()).Scan(before.ActiveConfiguration, preview: false);
                    if (before.SavedRevision != active || moves.Any(m => !fresh.updates.Contains(m) ||
                       !next.Rules.Any(r => r.Id.ToString() == m.id && r.Executable == m.to)) ||
                       fresh.updates.Any(m => next.Rules.Any(r => r.Id.ToString() == m.id && r.Executable == m.from)))
                        return Reply("pathChanged", before);
                }
                run = activeRun;
                var receipt = await client.Send<DailyApplyAccepted>(DailyRoutingProtocol.Apply, new DailyApplyPayload
                {
                    RunId = run,
                    ExpectedSavedRevision = revision,
                    ExpectedActiveSavedRevision = active,
                    ExpectedPublicationId = publication,
                    Configuration = next
                });
                if (receipt.RunId != run || receipt.SavedRevision != checked(revision + 1))
                    return new("uncertain");
                op = receipt.OperationId;
            }
            // Retry the read only. Never issue a second command on timeout.
            var started = Environment.TickCount64;
            foreach (var delay in new[] { 0, 180, 350, 650, 1100, 1500 })
            {
                if (Environment.TickCount64 - started > 4500)
                    break;
                if (delay != 0)
                    await Task.Delay(delay);
                DailyRoutingState s;
                try
                {
                    s = await Read();
                }
                catch (Exception)
                {
                    continue;
                }
                if (s.RunId != run)
                    return Reply("conflict", s);
                if (cmd.op == "daily.stop")
                {
                    if (s.State == ExperimentalRunState.Stopped)
                        return Reply("stopped", s);
                }
                else if (cmd.op == "daily.start")
                {
                    if (s.State == ExperimentalRunState.Running && s.ActiveSavedRevision == revision &&
                       ServiceEditor.Same(s.ActiveConfiguration, before.SavedConfiguration!))
                        return Reply("started", s) with
                        {
                            pathNotice = Notice(original, s.ActiveConfiguration)
                        };
                    if (s.State == ExperimentalRunState.Stopped)
                        return Reply("failed", s);
                }
                else
                {
                    if (s.ApplyOperationId != op || s.SavedRevision != revision + 1)
                        return Reply("conflict", s);
                    if (s.State == ExperimentalRunState.Running && s.ApplyPhase == DailyApplyPhase.Rejected &&
                       s.ActivePublicationId == before.ActivePublicationId && s.ActiveSavedRevision == before.ActiveSavedRevision)
                        return Reply("rejected", s, op);
                    if (s.State == ExperimentalRunState.Running && s.ApplyPhase == DailyApplyPhase.Confirmed &&
                       s.ActiveSavedRevision == s.SavedRevision && s.ActivePublicationId != before.ActivePublicationId &&
                       ServiceEditor.Same(s.ActiveConfiguration, next!))
                        return Reply("applied", s, op) with
                        {
                            pathNotice = Notice(original, s.ActiveConfiguration)
                        };
                }
            }
            return new("uncertain", operation: op);
        }
        catch (RoutingServiceException ex)
        {
            return new(ex.Code switch
            {
                "run_conflict" or "revision_conflict" => "conflict",
                "application_path_unavailable" when cmd.op == "daily.start" => "startPath",
                "application_path_unavailable" when cmd.op == "daily.apply" => "applyPath",
                "owner_check_failed" when cmd.op == "daily.start" => "ownerCheck",
                "credential_unavailable" => "credentialUnavailable",
                "empty_policy_unsupported" => "empty",
                "online_apply_unvalidated" => "unsupported",
                _ => "refused"
            });
        }
        catch (Exception)
        {
            return new("uncertain");
        }
    }
}
