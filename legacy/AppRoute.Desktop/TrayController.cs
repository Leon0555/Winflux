using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace AppRoute.Desktop;

internal interface ITrayIcon : IDisposable
{
    bool Available { get; }
    event Action? OpenRequested;
    event Action? ExitRequested;
    event Action? MenuOpening;
    event Action? StartRequested;
    event Action? StopRequested;
    void SetRoutingState(TrayRoutingState state);
}

internal sealed class NativeTrayIcon : ITrayIcon
{
    readonly Forms.NotifyIcon icon;
    readonly System.Drawing.Icon brandIcon;
    readonly Forms.ContextMenuStrip menu;
    readonly Forms.ToolStripMenuItem statusItem, startItem, stopItem;
    public event Action? OpenRequested;
    public event Action? ExitRequested;
    public event Action? MenuOpening;
    public event Action? StartRequested;
    public event Action? StopRequested;
    public bool Available => icon.Visible && FindWindow("Shell_TrayWnd", null) != IntPtr.Zero;
    public NativeTrayIcon()
    {
        System.Drawing.Icon? createdIcon = null;
        Forms.ContextMenuStrip? createdMenu = null;
        Forms.NotifyIcon? createdNotify = null;
        try
        {
            createdIcon = BrandIcon.CreateNative();
            createdMenu = new Forms.ContextMenuStrip();
            createdNotify = new Forms.NotifyIcon { Icon = createdIcon, Text = "Winflux", ContextMenuStrip = createdMenu };
            var createdStatus = new Forms.ToolStripMenuItem("状态：未读取") { Enabled = false };
            var createdStart = new Forms.ToolStripMenuItem("启动", null, (_, _) => StartRequested?.Invoke()) { Enabled = false };
            var createdStop = new Forms.ToolStripMenuItem("停止当前运行", null, (_, _) => StopRequested?.Invoke()) { Enabled = false };
            createdMenu.Items.Add(createdStatus); createdMenu.Items.Add(createdStart); createdMenu.Items.Add(createdStop); createdMenu.Items.Add(new Forms.ToolStripSeparator());
            createdMenu.Opening += (_, _) => MenuOpening?.Invoke();
            createdMenu.Items.Add("打开 Winflux", null, (_, _) => OpenRequested?.Invoke());
            createdMenu.Items.Add("退出 Winflux", null, (_, _) => ExitRequested?.Invoke());
            createdNotify.DoubleClick += (_, _) => OpenRequested?.Invoke();
            createdNotify.Visible = true;
            brandIcon = createdIcon; menu = createdMenu; icon = createdNotify; statusItem = createdStatus; startItem = createdStart; stopItem = createdStop;
        }
        catch { createdNotify?.Dispose(); createdMenu?.Dispose(); createdIcon?.Dispose(); throw; }
    }
    public void SetRoutingState(TrayRoutingState value)
    {
        string text = value.Text.Replace('\r', ' ').Replace('\n', ' '); if (text.Length > 80) text = text[..80] + "…";
        statusItem.Text = "状态：" + text; startItem.Enabled = value.CanStart; stopItem.Enabled = value.CanStop;
    }
    public void Dispose() { icon.Visible = false; icon.Dispose(); menu.Dispose(); brandIcon.Dispose(); }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string className, string? windowName);
}

internal sealed class TrayController : IDisposable
{
    readonly Window window; readonly ITrayIcon tray; readonly IRoutingTray? routing; HwndSource? source; bool disposed; bool hidden; bool restoring;
    WindowState restoreState = WindowState.Normal;
    static readonly uint TaskbarCreated = RegisterWindowMessage("TaskbarCreated");
    public TrayController(Window window, ITrayIcon tray, IRoutingTray? routing = null)
    {
        this.window = window; this.tray = tray; this.routing = routing;
        tray.OpenRequested += Restore; tray.ExitRequested += Exit; tray.MenuOpening += MenuOpening; tray.StartRequested += StartRequested; tray.StopRequested += StopRequested;
        if (routing is not null) routing.TrayStateChanged += OnTrayStateChanged;
        tray.SetRoutingState(routing?.GetTrayState() ?? new("当前模式不支持托盘启停", false, false));
        window.StateChanged += StateChanged; window.SourceInitialized += SourceInitialized; window.Closed += Closed;
    }
    void SourceInitialized(object? sender, EventArgs e) { source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle); source?.AddHook(WindowMessage); }
    IntPtr WindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // If Explorer restarts while the window is hidden, make it recoverable even if the icon was lost.
        if ((uint)msg == TaskbarCreated && hidden) window.Dispatcher.BeginInvoke(new Action(Restore));
        return IntPtr.Zero;
    }
    void StateChanged(object? sender, EventArgs e)
    {
        if (restoring) return;
        if (window.WindowState != WindowState.Minimized) { restoreState = window.WindowState; return; }
        if (!tray.Available) return; // Keep the ordinary taskbar button when the notification area is unavailable.
        hidden = true; window.Hide();
    }
    void Restore()
    {
        if (disposed) return;
        var target = restoreState;
        restoring = true;
        try
        {
            hidden = false;
            if (!window.IsVisible) window.Show();
            window.WindowState = target;
            window.Activate();
        }
        finally { restoring = false; }
    }
    void OnTrayStateChanged(TrayRoutingState value) { if (!disposed) tray.SetRoutingState(value); }
    async void MenuOpening() { if (disposed || routing is null) return; tray.SetRoutingState(new("正在读取服务状态", false, false)); try { await routing.TrayRefresh(); if (!disposed) tray.SetRoutingState(routing.GetTrayState()); } catch { if (!disposed) tray.SetRoutingState(new("服务状态不可用", false, false)); } }
    async void StartRequested() { if (disposed || routing is null || !routing.GetTrayState().CanStart) return; try { await routing.TrayStart(); } catch { if (!disposed) tray.SetRoutingState(new("启动结果待核查", false, false)); } }
    async void StopRequested() { if (disposed || routing is null || !routing.GetTrayState().CanStop) return; try { await routing.TrayStop(); } catch { if (!disposed) tray.SetRoutingState(new("停止结果待核查", false, false)); } }
    void Exit() => window.Close();
    void Closed(object? sender, EventArgs e) => Dispose();
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        tray.OpenRequested -= Restore; tray.ExitRequested -= Exit; tray.MenuOpening -= MenuOpening; tray.StartRequested -= StartRequested; tray.StopRequested -= StopRequested;
        if (routing is not null) routing.TrayStateChanged -= OnTrayStateChanged;
        window.StateChanged -= StateChanged; window.SourceInitialized -= SourceInitialized; window.Closed -= Closed;
        source?.RemoveHook(WindowMessage); tray.Dispose();
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
}


