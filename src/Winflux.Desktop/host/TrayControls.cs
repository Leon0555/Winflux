using AppRoute.Contracts;
using Forms = System.Windows.Forms;

internal sealed partial class Program
{
    readonly System.Windows.Threading.DispatcherTimer pathTimer = new() { Interval = TimeSpan.FromMilliseconds(2500) };
    ServiceControl? follower;
    bool checkingPaths, cleanSuspend;
    string? lastPathNotice, autoIssue;
    (Guid? run, string? revision, string message)? unread;

    void WatchPaths(string? state)
    {
        if (!controlService)
            return;
        if (state == "Running" && !pathTimer.IsEnabled)
            pathTimer.Start();
        if (state is "Idle" or "Stopped")
        {
            pathTimer.Stop();
            lastPathNotice = null;
            autoIssue = null;
            follower = null;
            unread = null;
        }
    }

    bool InTray => window == null || !window.IsVisible || window.WindowState == System.Windows.WindowState.Minimized;
    async Task<bool> CanFollow(int ticket)
    {
        if (exiting || editing || ticket != readGeneration || !pathTimer.IsEnabled)
            return false;
        if (window == null && web == null)
            return true;
        if (!ready || web?.CoreWebView2 is not { } core || core.Source != PageUrl)
            return false;
        if (InTray && cleanSuspend)
            return true;
        if (await PendingEditor(core))
            return false;
        return !exiting && !editing && ticket == readGeneration && web?.CoreWebView2 == core && pathTimer.IsEnabled;
    }

    // The shell can silently suppress a notification. Retain just the latest
    // unopened message in memory, scoped to the confirmed run and revision.
    string? PathNotice(ServiceEditor.Result result)
    {
        if (exiting || result.pathNotice is not { } message)
            return null;
        lastPathNotice = null;
        autoIssue = null;
        unread = null;
        if (!InTray && ready && web?.CoreWebView2?.Source == PageUrl)
            return message;
        unread = (result.view?.runId, result.view?.activeRevision, message);
        tray.ShowBalloonTip(5000, result.status == "started" ? "Winflux · 代理已启动" : "Winflux · 规则已更新",
            message, Forms.ToolTipIcon.Info);
        return null;
    }

    string? ReturningNotice(ServiceSnapshot.View view)
    {
        if (unread is not { } item || InTray || editing || view.state != "Running" || view.stopPending)
            return null;
        unread = null;
        return item.run == view.runId && item.revision == view.activeRevision ? item.message : null;
    }

    async void CheckPaths(object? sender, EventArgs e)
    {
        if (exiting || editing || checkingPaths || !pathTimer.IsEnabled)
            return;
        checkingPaths = true;
        var ticket = readGeneration;
        try
        {
            var monitor = follower ??= new ServiceControl(daily);
            Task<bool> Ready() => app.Dispatcher.InvokeAsync(() => CanFollow(ticket)).Task.Unwrap();
            var result = await Task.Run(() => monitor.FollowApps(Ready));
            if (exiting || result == null || editing || ticket != readGeneration || monitor != follower)
                return;
            WatchPaths(result.view?.state);
            if (result.status == "stopped")
                return;
            string? pathNotice = null;
            if (result.status == "applied")
            {
                readGeneration++;
                pathNotice = PathNotice(result);
            }
            else
            {
                var issue = result.status switch
                {
                    "missing" => "有程序路径需要核对，请在规则页重新选择程序。",
                    "limit" => "本次已应用 20 次，请停止并重新启动代理。",
                    "rejected" => "路径更新未生效，请核对规则。原线路仍在使用。",
                    _ => "未能确认路径更新，请核对规则。新版程序可能直接联网。"
                };
                var key = result.view?.runId + "|" + result.view?.revision + "|" + issue;
                if (lastPathNotice == key)
                    return;
                lastPathNotice = key;
                autoIssue = issue;
                if (InTray)
                    tray.ShowBalloonTip(5000, "Winflux", issue, Forms.ToolTipIcon.Warning);
            }
            if (!InTray && web?.CoreWebView2 is { } core && core.Source == PageUrl)
                core.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(new
                {
                    op = "daily.auto",
                    result.status,
                    pathNotice
                }));
        }
        catch (Exception) { /* A failed observation must not interfere with Stop. */ }
        finally
        {
            checkingPaths = false;
        }
    }

    void AttachTrayControls(Forms.ContextMenuStrip menu)
    {
        pathTimer.Tick += CheckPaths;
        tray.BalloonTipClicked += (_, _) =>
        {
            unread = null;
            Activate();
        };
        var item = new Forms.ToolStripMenuItem("读取后台中…") { Enabled = false };
        menu.Items.Add(item);
        ServiceEditor.Command? pending = null;
        int generation = 0;
        menu.Closed += (_, _) => generation++;
        menu.Opened += async (_, _) =>
        {
            int ticket = ++generation;
            pending = null;
            item.Enabled = false;
            item.Text = "读取后台中…";
            try
            {
                var state = await Task.Run(() => new ServiceControl(daily).Read());
                bool stop = ServiceControl.CanStop(state);
                bool start = ServiceControl.CanStart(state);
                if (start && ready && web?.CoreWebView2 is { } core && await PendingEditor(core))
                    start = false;
                if (ticket != generation || exiting)
                    return;
                item.Text = stop ? "停止代理" : start ? "启动代理" : "查看运行状态";
                item.Enabled = !editing;
                if (stop || start)
                    pending = new(stop ? "daily.stop" : "daily.start", Guid.NewGuid(),
                    state.SavedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture), runId: state.RunId);
            }
            catch (Exception)
            {
                if (ticket == generation && !exiting)
                {
                    item.Text = "查看运行状态";
                    item.Enabled = true;
                }
            }
        };
        item.Click += async (_, _) =>
        {
            var cmd = pending;
            if (exiting || editing)
                return;
            if (cmd == null)
            {
                Activate();
                return;
            }
            editing = true;
            readGeneration++;
            ServiceEditor.Result result;
            try
            {
                result = await Task.Run(() => new ServiceControl(daily).Execute(cmd));
            }
            finally
            {
                editing = false;
                readGeneration++;
            }
            if (exiting)
                return;
            WatchPaths(result.view?.state);
            var pathNotice = PathNotice(result);
            if (web?.CoreWebView2 is { } core && core.Source == PageUrl)
                core.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(new
                {
                    op = "daily.tray",
                    result.status,
                    result.view,
                    pathNotice
                }));
            if (result.status is "started" or "stopped")
            {
                if (result.pathNotice == null)
                    tray.ShowBalloonTip(2000, "Winflux", result.status == "started" ? "代理已启动" : "代理已停止", Forms.ToolTipIcon.Info);
            }
            else
            {
                string message = result.status == "startPath"
                    ? "代理未启动。请在规则页重新选择或停用无法读取的程序。"
                    : result.status == "ownerCheck"
                    ? "无法识别连接所属的应用，代理未启动。请检查后台服务后重试。"
                    : "操作未确认，请查看运行状态。";
                tray.ShowBalloonTip(3000, "Winflux", message, Forms.ToolTipIcon.Warning);
                Activate();
            }
        };
    }
}
