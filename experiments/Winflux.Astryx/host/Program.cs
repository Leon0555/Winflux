using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Forms = System.Windows.Forms;

internal sealed partial class Program : IDisposable
{
    readonly System.Windows.Application app = new() { ShutdownMode = ShutdownMode.OnExplicitShutdown };
    readonly Forms.NotifyIcon tray = new() { Text = Tag, Icon = System.Drawing.SystemIcons.Application };
    readonly System.Drawing.Icon orangeIcon = new(Path.Combine(AppContext.BaseDirectory, "Winflux.ico"));
#if !WINFLUX_INSTALLED
    readonly string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    readonly bool measure, capture, fresh;
#endif
    readonly string output, profile;
    bool firstWindow = true;
    readonly bool controlService, editService, serviceView, verifyService, catalogCheck, releaseTest, suspend, test;
    Window? window;
    WebView2? web;
    Task? closing;
    string? snapshot;
    bool exiting, ready, suspended, allowClose;
    double width = 1200, height = 780;
    WindowState normal = WindowState.Normal;
#if WINFLUX_INSTALLED
    // One per desktop process. Recreating WebView2 from the tray reuses the result.
    readonly ReleaseCheck updates=new();
    internal static string Tag => "Winflux";
#else
    internal static string Tag => "Winflux  ·  Astryx 15  /  模拟数据";
#endif

    [STAThread]
    static int Main(string[] args)
    {
#if WINFLUX_INSTALLED
        if(args.Length!=0)return 2;
        using var activate=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\Winflux.Desktop.Show",out var first);
        if(!first)
        {
            activate.Set();
            return 0;
        }
        using var lab=new Program(args);
        var wake=ThreadPool.RegisterWaitForSingleObject(activate,(_,_)=>{
            if(!lab.app.Dispatcher.HasShutdownStarted)lab.app.Dispatcher.InvokeAsync(lab.Activate);
        },null,Timeout.Infinite,false);
#else
        using var lab = new Program(args);
        using var mutex = new Mutex(true, @"Local\WinfluxAstryxLab-" + Path.GetFileName(lab.profile), out var first);
        if (!first)
        {
            System.Windows.MessageBox.Show("实验窗口已打开。请双击托盘中的 Winflux 实验图标恢复。", Tag);
            return 0;
        }
#endif
        lab.app.Startup += async (_, _) =>
        {
            try
            {
                lab.tray.Visible = true;
                await lab.Open();
#if !WINFLUX_INSTALLED
                if (lab.verifyService)
                    await lab.VerifyServiceView();
                if (lab.releaseTest)
                    await lab.TestRelease();
                if (lab.catalogCheck)
                    await lab.CheckCatalog();
#endif
            }
            catch (Exception e)
            {
                lab.Fail(e);
            }
        };
#if WINFLUX_INSTALLED
        try
        {
            return lab.app.Run();
        }finally
        {
            wake.Unregister(null);
        }
#else
        return lab.app.Run();
#endif
    }

    Program(string[] args)
    {
#if WINFLUX_INSTALLED
        test=verifyService=catalogCheck=releaseTest=false;
        serviceView=editService=controlService=suspend=true;
        string home=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Winflux");
        output=Path.Combine(home,"logs");
        profile=Path.Combine(home,"WebView2");
#else
        catalogCheck = args.Contains("--catalog-check");
        measure = args.Contains("--bench");
        fresh = args.Contains("--fresh");
        capture = args.Contains("--capture");
        releaseTest = args.Contains("--release-test");
        test = measure || capture || releaseTest;
        verifyService = args.Contains("--verify-service");
        controlService = args.Contains("--service-control");
        editService = controlService || args.Contains("--service-edit");
        if (editService && (verifyService || args.Contains("--service-view") || (controlService && args.Contains("--service-edit"))))
            throw new ArgumentException("Select one service mode");
        serviceView = editService || verifyService || args.Contains("--service-view");
        if (serviceView && (test || catalogCheck))
            throw new ArgumentException("Service and simulation modes are mutually exclusive");
        if (serviceView)
            tray.Text = controlService ? "Winflux · 运行控制" : editService ? "Winflux · 配置管理" : "Winflux · 后台只读";
        suspend = args.Contains("--suspend") || !test;
        output = Path.Combine(root, "benchmarks", serviceView ? "integration" : "integration-mock");
        Directory.CreateDirectory(output);
        profile = Path.Combine(
            root,
            "profiles",
            verifyService ? "service-check" : controlService ? "service-control" : editService ? "service-edit" : serviceView ? "service-view" : catalogCheck ? "catalog-check" : fresh ? "fresh-" + Guid.NewGuid().ToString("N") : releaseTest ? "release-test" : test ? "bench" : "integration-mock");
#endif
        tray.Icon = orangeIcon;
        tray.DoubleClick += (_, _) => Activate();
        tray.ContextMenuStrip = new Forms.ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add(serviceView ? "打开 Winflux" : "打开实验窗口", null, (_, _) => Activate());
        if (controlService)
            AttachTrayControls(tray.ContextMenuStrip);
        tray.ContextMenuStrip.Items.Add(serviceView ? "退出 Winflux" : "退出实验", null, async (_, _) =>
        {
            if (editService && ready && web?.CoreWebView2 is { } core && await PendingEditor(core))
            {
                Restore();
                if (System.Windows.MessageBox.Show(window!, "仍有编辑或保存结果未确认。退出后不能恢复未保存的内容，确定退出？",
                    tray.Text, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
            }
            Exit();
        });
    }

    public void Dispose()
    {
#if WINFLUX_INSTALLED
        updates.Dispose();
#endif
        pathTimer.Stop();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        orangeIcon.Dispose();
    }
    void Report(string name, string message)
    {
        try
        {
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, name), message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(ex.GetType().Name);
        }
    }
    void Fail(Exception e)
    {
        Report("host-error.log", serviceView ? e.GetType().Name : e.ToString());
        if (!test && !verifyService)
            System.Windows.MessageBox.Show(serviceView ?
            "无法加载 Winflux 窗口。请检查 Microsoft Edge WebView2 运行时和安装文件。" : "窗口加载失败，请检查本地预览文件。", serviceView ? tray.Text : Tag);
        Exit(1);
    }
    void Exit(int code = 0)
    {
        exiting = true;
        tray.Visible = false;
        window?.Close();
        app.Shutdown(code);
    }
    async void Activate()
    {
        try
        {
            await Open();
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }
    void Restore()
    {
        if (window is null || web is null)
            return;
        cleanSuspend = false;
        if (suspend && web.CoreWebView2 is { } core)
        {
            core.Resume();
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            web.Visibility = Visibility.Visible;
        }
        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = normal;
        if (!test)
            window.Activate();
    }
    async void Minimize(object? sender, EventArgs args)
    {
        if (window is null || window != sender || web is null)
            return;
        if (window.WindowState != WindowState.Minimized)
        {
            normal = window.WindowState;
            return;
        }
        window.Hide();
        if (!suspend || web.CoreWebView2 is not { } core)
            return;
        try
        {
            if (controlService)
            {
                if (!ready || await PendingEditor(core) || web?.CoreWebView2 != core || !InTray)
                    return;
                cleanSuspend = true;
            }
            web.Visibility = Visibility.Hidden;
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            suspended = await core.TrySuspendAsync();
            if (window?.IsVisible == true && web?.CoreWebView2 == core)
                core.Resume();
        }
        catch (Exception ex)
        {
            if (test && !exiting)
                Fail(ex);
        }
    }

    void Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (allowClose || exiting || window is null || web is null)
            return;
        e.Cancel = true;
        if (closing is { IsCompleted: false })
            return;
        closing = Release(window, web);
    }
    // Store only this session in host memory. No credentials or catalog are captured.
    async Task Release(Window target, WebView2 control)
    {
        await Task.Yield(); // Leave the WPF Closing handler before calling Close again.
        if (exiting)
            return;
        var core = control.CoreWebView2;
        target.IsEnabled = false;
        if (editService && ready && core != null)
        {
            // Keep an incomplete editor or unconfirmed save alive when closing to the tray.
            if (await PendingEditor(core))
            {
                if (!exiting && window == target)
                {
                    target.IsEnabled = true;
                    target.Hide();
                }
                return;
            }
        }
        if (!serviceView && ready && core != null)
        {
            try
            {
                string data = "null";
                for (int attempt = 0; attempt < 24 && data == "null"; attempt++)
                {
                    if (attempt > 0)
                        await Task.Delay(50);
                    data = await core.ExecuteScriptAsync("window.sessionForTray?.() ?? null").WaitAsync(TimeSpan.FromSeconds(2));
                }
                if (data == "null")
                    throw new InvalidOperationException("Session still busy");
                snapshot = data;
            }
            catch (Exception ex)
            {
                if (!exiting)
                {
                    target.IsEnabled = true;
                    if (test)
                        throw;
                    System.Windows.MessageBox.Show(target, "页面仍有操作未完成，已保留窗口，请稍后再试。", Tag);
                    Debug.WriteLine(ex);
                }
                return;
            }
        }
        if (exiting)
            return;
        if (target.WindowState == WindowState.Normal)
        {
            width = target.Width;
            height = target.Height;
        }
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (core != null)
            core.Environment.BrowserProcessExited += (_, a) => exited.TrySetResult(a.BrowserProcessExitKind == CoreWebView2BrowserProcessExitKind.Normal);
        ready = false;
        allowClose = true;
        target.Close();
        allowClose = false;
        if (core != null)
        {
            var result = await Task.WhenAny(exited.Task, Task.Delay(5000));
            if (result != exited.Task || !await exited.Task)
            {
                Report("exit.log", "Browser exit not confirmed");
                if (releaseTest)
                    throw new InvalidOperationException("WebView2 normal exit was not confirmed");
            }
        }
    }

    async Task Open()
    {
        if (closing is not null)
            await closing;
        closing = null;
        if (exiting)
            return;
        if (window != null)
        {
            Restore();
            return;
        }
        var view = web = new WebView2();
        var target = window = new Window
        {
            Title = serviceView ? tray.Text : Tag,
            Width = width,
            Height = height,
            MinWidth = 900,
            MinHeight = 600,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowActivated = !test && !catalogCheck && !verifyService,
            WindowState = normal,
            Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Winflux.ico")))
        };
        AttachFrame(target, view);
        target.StateChanged += Minimize;
        target.Closing += Closing;
        target.Closed += (_, _) =>
        {
            cleanSuspend = false;
            target.Content = null;
            view.Dispose();
            web = null;
            window = null;
            if (!editing)
                pendingLogins.Clear();
            if (app.MainWindow == target)
                app.MainWindow = null;
        };
        app.MainWindow = target;
        target.Show();
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, profile);
            if (target != window)
                return;
            await view.EnsureCoreWebView2Async(env);
            if (target != window)
                return;
            var core = view.CoreWebView2;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            core.WebMessageReceived += (sender, e) =>
            {
                if (window != target || e.Source != PageUrl + (test ? "?bench=1" : ""))
                    return;
                switch (e.WebMessageAsJson)
                {
                    case "\"frame:dark\"":
                        SetFrame(target, FrameTheme.Dark);
                        break;
                    case "\"frame:dark:modal\"":
                        SetFrame(target, FrameTheme.Dark, true);
                        break;
                    case "\"frame:neutral\"":
                        SetFrame(target, FrameTheme.Neutral);
                        break;
                    case "\"frame:neutral:modal\"":
                        SetFrame(target, FrameTheme.Neutral, true);
                        break;
                    case "\"frame:mist\"":
                        SetFrame(target, FrameTheme.Mist);
                        break;
                    case "\"frame:mist:modal\"":
                        SetFrame(target, FrameTheme.Mist, true);
                        break;
                    case "{\"op\":\"daily.read\"}" when serviceView:
                        _ = ReadService(core);
                        break;
                    default:
                        if (editService && TryEditMessage(core, e.WebMessageAsJson))
                            break;
                        if (!test)
                            OnMessage(sender, e);
                        break;
                }
            };
            const string origin = "https://winflux.test/";
            core.NavigationStarting += (_, e) => e.Cancel = serviceView ? e.Uri != PageUrl : !e.Uri.StartsWith(origin, StringComparison.Ordinal);
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
#if WINFLUX_INSTALLED
        UseInstalledPages(core,env);
#else
            core.WebResourceRequested += (_, e) =>
            {
                if (!e.Request.Uri.StartsWith(origin, StringComparison.Ordinal))
                    e.Response = env.CreateWebResourceResponse(null, 403, "Local content only", "");
            };
            core.SetVirtualHostNameToFolderMapping("winflux.test", Path.Combine(AppContext.BaseDirectory, "web"), CoreWebView2HostResourceAccessKind.Deny);
#endif
            await core.AddScriptToExecuteOnDocumentCreatedAsync("window.addEventListener('error',e=>window.labError=e.message)");

            if (serviceView)
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                "if(location.href==='https://winflux.test/index.html'){window.winfluxReadOnly=true;window.winfluxEditor=" + (editService ? "true" : "false") +
                ";window.winfluxControl=" + (controlService ? "true" : "false") + ";}");
            string? firstScript = controlService && firstWindow ? await core.AddScriptToExecuteOnDocumentCreatedAsync("if(window===top)window.winfluxFirst=true") : null;
            firstWindow = false;
            if (editService)
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            if (snapshot != null)
            {
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    "if(location.origin==='https://winflux.test')window.trayData=JSON.parse(" + JsonSerializer.Serialize(snapshot) + ");");
            }
            core.Navigate(origin + "index.html" + (test ? "?bench=1" : ""));
            for (int i = 0; i < 300 && target == window; i++)
            {
                if (await core.ExecuteScriptAsync("document.documentElement.dataset.ready==='true'") == "true")
                {
                    ready = true;
                    break;
                }
                await Task.Delay(25);
            }
            if (target != window)
                return;
            if (firstScript != null)
                core.RemoveScriptToExecuteOnDocumentCreated(firstScript);
            if (!ready)
                throw new TimeoutException(await core.ExecuteScriptAsync("[location.href,document.title,window.labError]"));
            var corners = await core.ExecuteScriptAsync("getComputedStyle(document.documentElement).getPropertyValue('--wf-radius').trim()");
            if (window != target)
                return;
            smoothRail = corners == "\"14px\"";
            if (target.Content is System.Windows.Controls.Grid frame && frame.Children[2] is System.Windows.Controls.Border rail)
                rail.Clip = RailClip(rail.Width, rail.Height, smoothRail);
            snapshot = null;
#if !WINFLUX_INSTALLED
            if (measure)
            {
                await Measure.Run(target, Restore, output, fresh ? "fresh" : suspend ? "suspend" : "astryx", () => env.GetProcessInfos().Select(p => p.ProcessId));
                if (suspend && !suspended)
                    throw new InvalidOperationException("Suspend did not complete");
                Exit();
            }
            else if (capture)
            {
                async Task Save(string name)
                {
                    await Task.Delay(400);
                    using var stream = File.Create(Path.Combine(output, name + ".png"));
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                    CheckBrand(target);
                    CaptureWindow(target, name);
                }
                async Task CheckModal(string name)
                {
                    await core.ExecuteScriptAsync("document.querySelector('header button').click()");
                    await Save(name);
                    if (await core.ExecuteScriptAsync("!!document.querySelector('dialog[open]')") != "true")
                        throw new InvalidOperationException("Dialog not open: " + name);
                    await core.ExecuteScriptAsync("document.querySelector('dialog header button, dialog button').click()");
                    await Task.Delay(300);
                    if (await core.ExecuteScriptAsync("!!document.querySelector('dialog[open]')") != "false")
                        throw new InvalidOperationException("Dialog not dismissed: " + name);
                }
                await Save("overview");
                foreach (var pair in new[] { ("规则", "rules"), ("代理", "proxies"), ("连接", "connections"), ("设置", "settings") })
                {
                    await core.ExecuteScriptAsync($"document.querySelector('[data-page=\"{pair.Item1}\"]').click()");
                    if (pair.Item1 is "规则" or "代理")
                        await CheckModal("modal-" + pair.Item2);
                    await Save(pair.Item2);
                }
                target.Width = 900;
                target.Height = 600;
                await core.ExecuteScriptAsync("document.querySelector('[data-page=\"概览\"]').click()");
                await Save("minimum");
                await core.ExecuteScriptAsync("document.querySelector('[data-page=\"规则\"]').click()");
                await Save("compact");
                target.Width = 1176;
                target.Height = 780;
                async Task OpenPage(string name)
                {
                    await core.ExecuteScriptAsync($"document.querySelector('[data-page=\"{name}\"]').click()");
                    await Task.Delay(180);
                }
                async Task PickTheme(string name)
                {
                    await core.ExecuteScriptAsync($"Array.from(document.querySelectorAll('.themes button')).find(b=>b.textContent==='{name}').click()");
                    await Task.Delay(180);
                }
                await OpenPage("概览");
                await core.ExecuteScriptAsync("document.querySelector('.power').click()");
                foreach (var (name, file) in new[] { ("落日橙", "neutral"), ("科技蓝", "mist") })
                {
                    await OpenPage("设置");
                    await PickTheme("浅色");
                    await PickTheme(name);
                    await OpenPage("概览");
                    await Task.Delay(2500);
                    await Save(file);
                }
                await OpenPage("设置");
                await Task.Delay(250);
                await Save("blue-settings");
                await OpenPage("规则");
                await Save("blue-rules");
                await CheckModal("modal-blue");
                await OpenPage("设置");
                await PickTheme("落日橙");
                await OpenPage("代理");
                await Save("protocol");
                target.Width = 1512;
                target.Height = 906;
                target.Left = Math.Max(0, (SystemParameters.WorkArea.Width - 1512) / 2);
                target.Top = Math.Max(0, (SystemParameters.WorkArea.Height - 906) / 2);
                await core.ExecuteScriptAsync("document.querySelector('[data-page=\"设置\"]').click()");
                await Task.Delay(200);
                await core.ExecuteScriptAsync("Array.from(document.querySelectorAll('.themes button')).find(b=>b.textContent.includes('浅色')).click()");
                await Task.Delay(150);
                await core.ExecuteScriptAsync("document.querySelector('[data-page=\"规则\"]').click()");
                await Task.Delay(2500);
                await Save("wide");
                await OpenPage("设置");
                await PickTheme("科技蓝");
                await PickTheme("深色");
                await OpenPage("概览");
                await Save("dark");
                await OpenPage("规则");
                await CheckModal("modal-dark");
                await Save("dismiss-dark");
                target.WindowState = WindowState.Maximized;
                await Task.Delay(450);
                if (target.WindowState != WindowState.Maximized)
                    throw new InvalidOperationException("Maximize failed");
                var location = view.PointToScreen(new System.Windows.Point());
                File.AppendAllText(Path.Combine(output, "frame.txt"), $"maximized web origin {location}" + Environment.NewLine);
                target.WindowState = WindowState.Normal;
                await Task.Delay(250);
                if (target.WindowState != WindowState.Normal)
                    throw new InvalidOperationException("Restore failed");
                Exit();
            }
#endif
        }
        catch (Exception) when (window != target && !test) { }
    }
}
