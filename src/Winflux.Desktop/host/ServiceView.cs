using System.IO;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Desktop;

internal sealed partial class Program
{
    // Fixed operations only. No page-provided method names, SIDs, paths or pipe addresses.
    readonly RoutingClient daily = new(new BrokerPipeTransport(new WindowsBrokerInspector(3), 3));
    WindowSession? reading;
    int readingGeneration;

    readonly PendingLogins pendingLogins = new();
    bool editing;
    int readGeneration;
    void ServiceRequest(WindowSession core, JsonElement data)
    {
        var cmd = data.Deserialize<ServiceEditor.Command>();
        if (cmd == null) return;
        if (cmd.op == "daily.read")
        {
            if (cmd.ruleId != Guid.Empty)
                _ = ReadService(core, cmd.ruleId);
            return;
        }
        if (cmd.requestId != Guid.Empty) _ = RunEditor(core, cmd);
    }

    async Task RunEditor(WindowSession core, ServiceEditor.Command cmd)
    {
        ServiceEditor.Result result = new("busy");
        if (!editing)
        {
            editing = true;
            readGeneration++;
            try
            {
                result = await Task.Run(() => cmd.op is "daily.save" or "daily.test" or "daily.protect"
                ? new ServiceEditor(daily, pendingLogins).Execute(cmd) : new ServiceControl(daily, pending: pendingLogins).Execute(cmd));
                if (!Current(core) || result.status is "saved" or "applied" or "rejected")
                    pendingLogins.Clear();
            }
            finally
            {
                editing = false;
                readGeneration++;
            }
        }
        if (cmd.op != "daily.protect")
            WatchPaths(result.view?.state);
        if (result.status is "started" or "applied" or "saved")
        {
            lastPathNotice = null;
            autoIssue = null;
        }
        var pathNotice = PathNotice(result);
        if (Current(core))
            core.Send(new
            {
                op = "daily.result",
                cmd.requestId,
                result.status,
                result.revision,
                result.view,
                result.operation,
                result.auth,
                pathNotice
            });
    }

    async Task ReadService(WindowSession core, Guid? ruleId = null)
    {
        if ((reading == core && readingGeneration == readGeneration) || !Current(core))
            return;
        reading = core;
        int ticket = readingGeneration = readGeneration;
        try
        {
            var state = await Task.Run(() => daily.Send<DailyRoutingState>(DailyRoutingProtocol.GetState, new DailyGetStatePayload()));
            DailyConnectionsResult? records = null;
            try
            {
                records = await Task.Run(() => ServiceSnapshot.ReadHistory(daily, ruleId));
            }
            catch (Exception) { /* The status and configuration are still authoritative. */ }
            var config = state.State == ExperimentalRunState.Running ? state.ActiveConfiguration : state.SavedConfiguration;
            var plan = state.State is ExperimentalRunState.Running or ExperimentalRunState.Idle or ExperimentalRunState.Stopped
                ? await Task.Run(() => new AppPathUpdates().Scan(config)) : null;
            if (ticket != readGeneration || !Current(core))
                return;
            var data = ServiceSnapshot.Project(state, records) with
            {
                paths = plan,
                historyRuleId = ruleId,
                autoIssue = autoIssue
            };
            WatchPaths(data.state);
            core.Send(new
            {
                op = "daily.snapshot",
                data,
                pathNotice = ReturningNotice(data)
            });

        }
        catch (Exception)
        {
            if (ticket == readGeneration && Current(core))
                core.Send(new { op = "daily.snapshot", data = (object?)null });
        }
        finally
        {
            if (reading == core && ticket == readingGeneration)
                reading = null;
        }
    }

}
