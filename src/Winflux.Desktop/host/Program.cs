using System.Text.Json;
using System.Windows;
using Forms = System.Windows.Forms;

internal sealed partial class Program : IDisposable
{
    readonly System.Windows.Application app = new() { ShutdownMode = ShutdownMode.OnExplicitShutdown };
    readonly Forms.NotifyIcon tray = new() { Text = "Winflux" };
    readonly System.Drawing.Icon orangeIcon = new(Path.Combine(AppContext.BaseDirectory, "Winflux.ico"));
    readonly ReleaseCheck updates = new();
    WindowSession? ui;
    WindowPreferences? preferences = WindowPreferences.Read();
    object? snapshot;
    bool exiting, reopen, firstWindow = true;

    [STAThread]
    static int Main(string[] args)
    {
#if !WINFLUX_INSTALLED
        // Build-only solution target. Offline previews use the isolated frontend fixture.
        return 2;
#else
        if (args.Length != 0) return 2;
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Winflux.Desktop.Show", out var first);
        if (!first)
        {
            show.Set();
            return 0;
        }
        using var host = new Program();
        var wake = ThreadPool.RegisterWaitForSingleObject(show, (_, _) =>
        {
            if (!host.app.Dispatcher.HasShutdownStarted)
                host.app.Dispatcher.InvokeAsync(host.Activate);
        }, null, Timeout.Infinite, false);
        host.app.Startup += (_, _) =>
        {
            host.tray.Visible = true;
            host.Activate();
        };
        try { return host.app.Run(); }
        finally { wake.Unregister(null); }
#endif
    }

    Program()
    {
        tray.Icon = orangeIcon;
        tray.DoubleClick += (_, _) => Activate();
        var menu = tray.ContextMenuStrip = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 Winflux", null, (_, _) => Activate());
        AttachTrayControls(menu);
    }

    bool Current(WindowSession source) => !exiting && ui == source && !source.Closing;

    async Task Exit(Guid? menuRun)
    {
        if (exiting || editing) return;
        editing = true;
        readGeneration++;
        try
        {
            bool confirmedDraft = ui is { Ready: true, Pending: true, Closing: false };
            if (confirmedDraft && !ConfirmDiscard()) return;
            if (!await Task.Run(() => new ServiceControl(daily).ConfirmStoppedForExit(menuRun)))
            {
                Forms.MessageBox.Show("无法确认代理已停止，Winflux 未退出。请在概览中核查状态后重试。",
                    "Winflux", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Warning);
                return;
            }
            // The window can acquire an unsaved draft while the service is stopping.
            if (!confirmedDraft && ui is { Ready: true, Pending: true, Closing: false } && !ConfirmDiscard())
                return;
            exiting = true;
            pathTimer.Stop();
            if (ui == null) app.Shutdown();
            else ui.Close();
        }
        finally
        {
            editing = false;
            readGeneration++;
        }
    }

    bool ConfirmDiscard()
    {
        Activate();
        return Forms.MessageBox.Show(ui, "仍有编辑或保存结果未确认。退出后不能恢复未保存的内容，确定退出？",
            tray.Text, Forms.MessageBoxButtons.YesNo, Forms.MessageBoxIcon.Warning,
            Forms.MessageBoxDefaultButton.Button2) == Forms.DialogResult.Yes;
    }

    async void Activate()
    {
        if (exiting) return;
        if (ui is { } window)
        {
            if (window.Closing || window.Ready && !window.Visible) reopen = true;
            if (!window.Closing) window.Send(new { op = "host.show" });
            return;
        }
        try
        {
            var source = ui = new WindowSession(new { op = "host.init", first = firstWindow, session = snapshot, prefs = preferences });
            firstWindow = false;
            snapshot = null;
            await Task.Run(() => source.Run(data => app.Dispatcher.InvokeAsync(() => Receive(source, data)).Task));
        }
        catch (Exception error)
        {
            // No request payload, paths, credentials or endpoints in diagnostics.
            System.Diagnostics.Debug.WriteLine(error.GetType().Name);
        }
        bool normal = ui?.Closing == true;
        ui?.Dispose();
        ui = null;
        if (!editing) pendingLogins.Clear();
        if (exiting) app.Shutdown();
        else if (reopen)
        {
            reopen = false;
            Activate();
        }
        else if (!normal)
            tray.ShowBalloonTip(5000, "Winflux", "窗口未能正常运行。请双击托盘图标重新打开，核查代理状态。", Forms.ToolTipIcon.Warning);
    }

    void Receive(WindowSession source, JsonElement message)
    {
        if (!Current(source) || !message.TryGetProperty("op", out var field) || field.ValueKind != JsonValueKind.String) return;
        string op = field.GetString()!;
        switch (op)
        {
            case "host.ready":
                source.Painted();
                return;
            case "host.state":
                source.Pending = message.GetProperty("pending").GetBoolean();
                source.Visible = message.GetProperty("visible").GetBoolean();
                if (source.Visible) reopen = false;
                return;
            case "host.park":
                snapshot = message.TryGetProperty("session", out var view) ? TrayView.Capture(view) : null;
                source.Close();
                return;
            case "host.prefs":
                preferences = WindowPreferences.Parse(message.GetProperty("prefs"));
                if (!preferences.Save())
                    tray.ShowBalloonTip(3500, "Winflux", "无法保存偏好设置。本次退出后设置可能丢失。", Forms.ToolTipIcon.Warning);
                return;
            case "daily.read":
            case "daily.save":
            case "daily.test":
            case "daily.protect":
            case "daily.start":
            case "daily.stop":
            case "daily.apply":
            case "daily.clear":
                ServiceRequest(source, message);
                return;
            case "github":
            case "release.read":
            case "release.check":
            case "release.open":
            case "catalog":
            case "browse":
            case "restore":
            case "drop":
                var request = message.Deserialize<Request>();
                if (request != null && request.op == op)
                    _ = CatalogRequest(source, request);
                return;
        }
    }

    public void Dispose()
    {
        updates.Dispose();
        pathTimer.Stop();
        ui?.Dispose();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        orangeIcon.Dispose();
    }
}
