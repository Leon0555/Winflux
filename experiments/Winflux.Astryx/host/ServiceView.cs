using System.IO;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Desktop;
using Microsoft.Web.WebView2.Core;

internal sealed partial class Program
{
    // Fixed operations only. No page-provided method names, SIDs, paths or pipe addresses.
    readonly DailyClient daily = new(new ExperimentalPipeTransport(new WindowsBrokerInspector(3), 3));
    CoreWebView2? reading;
    int readingGeneration;
#if !WINFLUX_INSTALLED
    string? readEvidence;
#endif
    readonly PendingLogins pendingLogins = new();
    bool editing;
    int readGeneration;
    async Task<bool> PendingEditor(CoreWebView2 core)
    {
        if (cleanSuspend && InTray)
            return editing;
        try
        {
            return editing || await core.ExecuteScriptAsync("window.winfluxPending !== false").WaitAsync(TimeSpan.FromSeconds(2)) != "false";
        }
        catch (Exception)
        {
            return true;
        }
    }
    bool TryEditMessage(CoreWebView2 core, string message)
    {
        if (core.Source != PageUrl || message.Length > 262144)
            return true;
        ServiceEditor.Command? cmd;
        try
        {
            cmd = JsonSerializer.Deserialize<ServiceEditor.Command>(message);
        }
        catch (JsonException)
        {
            return true;
        }
        if (cmd == null)
            return false;
        if (cmd.op == "daily.read")
        {
            if (controlService && cmd.ruleId is Guid id && id != Guid.Empty)
                _ = ReadService(core, id);
            return true;
        }
        if (cmd.op is not ("daily.save" or "daily.test" or "daily.protect") &&
           (!controlService || cmd.op is not ("daily.start" or "daily.stop" or "daily.apply" or "daily.clear")))
            return false;
        _ = RunEditor(core, cmd);
        return true;
    }
    async Task RunEditor(CoreWebView2 core, ServiceEditor.Command cmd)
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
                if (result.status is "saved" or "applied" or "rejected")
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
        if (web?.CoreWebView2 == core && core.Source == PageUrl)
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                op = "daily.result",
                cmd.requestId,
                result.status,
                result.revision,
                result.view,
                result.operation,
                result.auth,
                pathNotice
            }));
    }

    async Task ReadService(CoreWebView2 core, Guid? ruleId = null)
    {
        if ((reading == core && readingGeneration == readGeneration) || core.Source != PageUrl)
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
            var plan = controlService && state.State is ExperimentalRunState.Running or ExperimentalRunState.Idle or ExperimentalRunState.Stopped
                ? await Task.Run(() => new AppPathUpdates().Scan(config)) : null;
            if (ticket != readGeneration || web?.CoreWebView2 != core || core.Source != PageUrl)
                return;
            var data = ServiceSnapshot.Project(state, records) with
            {
                paths = plan,
                historyRuleId = ruleId,
                autoIssue = autoIssue
            };
            WatchPaths(data.state);
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                op = "daily.snapshot",
                data,
                pathNotice = ReturningNotice(data)
            }));
#if !WINFLUX_INSTALLED
            if (verifyService)
                readEvidence = $"{state.State} proxies={data.config.proxies.Length} rules={data.config.rules.Length} records={data.history.Length} available={data.recordsAvailable}";
#endif
        }
        catch (Exception ex)
        {
#if !WINFLUX_INSTALLED
            if (verifyService)
                readEvidence = "unavailable " + ex.GetType().Name;
#else
            System.Diagnostics.Debug.WriteLine(ex.GetType().Name);
#endif
            if (ticket == readGeneration && web?.CoreWebView2 == core && core.Source == PageUrl)
                core.PostWebMessageAsJson("{\"op\":\"daily.snapshot\",\"data\":null}");
        }
        finally
        {
            if (reading == core && ticket == readingGeneration)
                reading = null;
        }
    }

#if !WINFLUX_INSTALLED
    // The check uses no screenshots, paths, endpoints or application names in its output.
    async Task VerifyServiceView()
    {
        for (int i = 0; i < 180 && readEvidence == null; i++)
            await Task.Delay(100);
        await Task.Delay(300);
        var ok = readEvidence != null && !readEvidence.StartsWith("unavailable");
        foreach (var (page, selector, field) in new[]{
            ("规则",".rule:not(.th):not(.empty)","rules"),("代理",".proxy:not(.th)","proxies"),("连接",".record:not(.th)","records")})
        {
            await Js($"document.querySelector('[data-page=\"{page}\"]').click()");
            await Task.Delay(170);
            string count = await Js($"document.querySelectorAll('{selector}').length");
            ok &= readEvidence?.Contains($" {field}={count} ") == true;
            ok &= await Js("document.querySelector('main').dataset.source==='service' && !document.querySelector('main header button:not(:disabled),.removeRule:not(:disabled),.lab [role=combobox]')") == "true";
        }
        File.WriteAllText(Path.Combine(output, "service-check.txt"), (ok ? "PASS " : "FAIL ") + readEvidence);
        Exit(ok ? 0 : 1);
    }
#endif
}
