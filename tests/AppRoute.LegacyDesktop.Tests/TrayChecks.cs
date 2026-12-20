using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using AppRoute.Contracts;

namespace AppRoute.Desktop;
internal static class TrayChecks
{
    sealed class FakeIcon : ITrayIcon
    {
        public bool Available { get; set; } = true; public int Disposals;
        public event Action? OpenRequested; public event Action? ExitRequested;
        public event Action? MenuOpening; public event Action? StartRequested; public event Action? StopRequested;
        public TrayRoutingState Current = new("", false, false);
        public void SetRoutingState(TrayRoutingState state) => Current = state;
        public void OpenMenu() => MenuOpening?.Invoke(); public void Start() => StartRequested?.Invoke(); public void Stop() => StopRequested?.Invoke();
        public void Open() => OpenRequested?.Invoke(); public void Exit() => ExitRequested?.Invoke();
        public void Dispose() => Disposals++;
    }
    sealed class StubTray : IRoutingTray
    {
        public int Reads, Starts, Stops;
        public TrayRoutingState Current = new("服务不可用", false, false);
        public event Action<TrayRoutingState>? TrayStateChanged;
        public TrayRoutingState GetTrayState() => Current;
        public Task TrayRefresh() { Reads++; Current = new("已停止", true, false); TrayStateChanged?.Invoke(Current); return Task.CompletedTask; }
        public Task TrayStart() { Starts++; Current = new("启动中", false, true); TrayStateChanged?.Invoke(Current); return Task.CompletedTask; }
        public Task TrayStop() { Stops++; Current = new("等待服务确认", false, false); TrayStateChanged?.Invoke(Current); return Task.CompletedTask; }
    }
    sealed class StubPage : StackPanel, IRoutingPage
    {
        public int Refreshes; public UIElement View => this;
        public void ConfigureDaily() { } public void SelectSection(string section) { }
        public Task Refresh() { Refreshes++; return Task.CompletedTask; }
    }
    internal static void WaitForDispatcher(Task task)
    {
        var dispatcher = Dispatcher.CurrentDispatcher; var frame = new DispatcherFrame();
        task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
        Dispatcher.PushFrame(frame); task.GetAwaiter().GetResult();
    }
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hwnd);
    static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
    static async Task WaitForSave(Func<bool> done)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!done()) await Task.Delay(30, deadline.Token);
    }

    static void CheckAutoSave(DailyConfiguration configuration)
    {
        var backend = new DailyChecks.Fake { CommitSaves = true, State = new() { State = ExperimentalRunState.Stopped,
            SavedRevision = 1, SavedConfiguration = configuration, ApplyPhase = DailyApplyPhase.None } };
        var page = new DailyPage(new RoutingClient(backend), () => BrokerAvailability.Running);
        var window = new MainWindow(false, dailyOverride: page) { ShowInTaskbar = false };
        window.Show(); Pump(); WaitForDispatcher(page.Refresh());
        var proxy = configuration.Upstreams.Single().Id;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.HoldNextSaveReceipt = held.Task;
        window.NavigateDaily("代理服务器");
        page.TestRename(proxy, "自动保存一");
        WaitForDispatcher(WaitForSave(() => backend.Mutations == 1));
        page.TestRename(proxy, "自动保存二");
        held.SetResult();
        WaitForDispatcher(WaitForSave(() => backend.Mutations == 2 && !page.TestDirty));
        if (backend.LastSaved?.Upstreams.Single().Name != "自动保存二" || !page.TestCanStart)
            throw new InvalidOperationException("later edit was lost during automatic save");

        backend.LoseNextSaveReceipt = true;
        page.TestRename(proxy, "回执丢失后核查");
        WaitForDispatcher(WaitForSave(() => backend.Mutations == 3 && !page.TestDirty));
        if (backend.State.SavedConfiguration?.Upstreams.Single().Name != "回执丢失后核查")
            throw new InvalidOperationException("automatic save was not reconciled from readback");

        var saved = backend.State;
        backend.State = saved with { State = ExperimentalRunState.Running, RunId = Guid.NewGuid(),
            ActiveConfiguration = saved.SavedConfiguration, ActiveSavedRevision = saved.SavedRevision, ActivePublicationId = Guid.NewGuid(), NativeRevision = 1 };
        WaitForDispatcher(page.Refresh());
        page.TestRename(proxy, "待应用");
        WaitForDispatcher(Task.Delay(300));
        if (backend.Mutations != 3 || !page.TestCanApply || !page.TestDirty)
            throw new InvalidOperationException("running change was automatically applied or saved");
        backend.State = saved;
        WaitForDispatcher(page.Refresh());
        WaitForDispatcher(WaitForSave(() => backend.Mutations == 4 && !page.TestDirty));

        page.TestRename(proxy, "关闭前保存");
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        WaitForDispatcher(WaitForSave(() => closed));
        if (backend.Mutations != 5 || backend.LastSaved?.Upstreams.Single().Name != "关闭前保存")
            throw new InvalidOperationException("close lost an automatic save");
    }
    static void AssertRestored(Window window, bool maximized)
    {
        Pump(); var hwnd = new WindowInteropHelper(window).Handle;
        if (!window.IsVisible || !IsWindowVisible(hwnd) || IsIconic(hwnd) || IsZoomed(hwnd) != maximized) throw new InvalidOperationException("native window is not restored");
    }
    internal static int Run()
    {
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            if (!BrandIcon.FrameSizes().SequenceEqual(new[] { 16, 20, 24, 32 })) throw new InvalidOperationException("icon frames invalid");
            using (var native = BrandIcon.CreateNative()) { if (native.Handle == IntPtr.Zero || BrandIcon.CreateWindowIcon().PixelWidth != 32) throw new InvalidOperationException("icon decoding failed"); }
            var oldContext = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try
            {
                int selections = 0, createdVersion = 0; var stub = new StubPage();
                var versioned = new RoutingSession(() => { selections++; return 3; }, version => { createdVersion = version; return stub; });
                WaitForDispatcher(versioned.Refresh()); WaitForDispatcher(versioned.Refresh());
                if (selections != 1 || createdVersion != 3 || stub.Refreshes != 2) throw new InvalidOperationException("v3 selection not pinned");
                int created = 0; var invalidVersion = new RoutingSession(() => 4, _ => { created++; return new StubPage(); }); WaitForDispatcher(invalidVersion.Refresh());
                if (created != 0) throw new InvalidOperationException("unknown version selected");
            }
            finally { SynchronizationContext.SetSynchronizationContext(oldContext); }
            var offlineFake = new ExperimentalChecks.PageFake();
            foreach (var (availability, expected) in new[] { (BrokerAvailability.NotInstalled, "未安装"), (BrokerAvailability.Stopped, "已停止") })
            {
                var offline = new ExperimentalPage(new ExperimentalClient(offlineFake), () => availability);
                var initial = new MainWindow(false, false, offline);
                if (initial.TestCurrentPage != "运行状态" || offline.TestMutationsEnabled) throw new InvalidOperationException("default entry invalid");
                initial.StartInitialAsync(false).GetAwaiter().GetResult();
                if (!offline.TestStatus.Contains(expected) || offline.TestMutationsEnabled || offlineFake.Reads != 0) throw new InvalidOperationException("offline status invalid");
            }
            var working = new ExperimentalChecks.PageFake(); var workingPage = new ExperimentalPage(new ExperimentalClient(working), () => BrokerAvailability.Running);
            var entry = new MainWindow(false, false, workingPage); entry.StartInitialAsync(false).GetAwaiter().GetResult();
            if (working.Reads != 1 || !workingPage.TestMutationsEnabled || !workingPage.TestStatus.Contains("空闲")) throw new InvalidOperationException("startup refresh invalid");
            working.FailRefresh = true; workingPage.TestEdit("192.0.2.7", "1080", [true, true, true, true, true]); workingPage.Refresh().GetAwaiter().GetResult();
            if (workingPage.TestMutationsEnabled || workingPage.TestAddress != "192.0.2.7" || !workingPage.TestStatus.Contains("暂不可用")) throw new InvalidOperationException("failed refresh invalid");
            var navFake = new ExperimentalChecks.PageFake(); var navPage = new ExperimentalPage(new ExperimentalClient(navFake), () => BrokerAvailability.Running);
            var daily = new MainWindow(false, false, navPage); daily.StartInitialAsync(false).GetAwaiter().GetResult();
            if (daily.ResizeMode != ResizeMode.CanResize || daily.Width != 1200 || daily.Height != 780 || daily.MinWidth != 900 || daily.MinHeight != 600)
                throw new InvalidOperationException("daily default window sizing invalid");
            var workArea150 = Rect.Transform(new Rect(0, 0, 1920, 1040), new System.Windows.Media.Matrix(2.0 / 3, 0, 0, 2.0 / 3, 0, 0));
            daily.Left = 300; daily.Top = 200;
            daily.FitDailyWindowToWorkArea(workArea150);
            if (daily.Width != 1200 || daily.Height != 693 || daily.MinWidth != 900 || daily.MinHeight != 600 ||
                daily.Left + daily.Width > workArea150.Right || daily.Top + daily.Height > workArea150.Bottom)
                throw new InvalidOperationException("daily window did not fit 150% work area");
            var smallerMonitor = new Rect(-880, 25, 880, 560);
            daily.FitDailyWindowToWorkArea(smallerMonitor);
            if (daily.Width != 880 || daily.Height != 560 || daily.MinWidth != 880 || daily.MinHeight != 560 ||
                daily.Left != smallerMonitor.Left || daily.Top != smallerMonitor.Top)
                throw new InvalidOperationException("daily window did not fit compact monitor");
            if (!daily.TestNavAutomationIds.SequenceEqual(new[] { "WinfluxNavStatus", "WinfluxNavProxy", "WinfluxNavRules", "WinfluxNavConnections", "WinfluxNavSettings" }) || daily.TestCurrentPage != "运行状态" || navPage.TestSections != (Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed) || !navPage.TestContinuous || navPage.TestDuration != "120") throw new InvalidOperationException("daily status or default mode invalid");
            daily.TestNavigate("代理服务器"); if (navPage.TestSections != (Visibility.Collapsed, Visibility.Visible, Visibility.Collapsed)) throw new InvalidOperationException("proxy page invalid");
            navPage.TestEdit("192.0.2.60", "1080", [true, true, true, true, true]); var retainedRule = navPage.TestFirstRuleControl;
            daily.TestNavigate("应用规则"); if (navPage.TestSections != (Visibility.Collapsed, Visibility.Collapsed, Visibility.Visible) || !navPage.TestStatus.Contains("有未保存编辑")) throw new InvalidOperationException("rule page or draft invalid");
            navFake.State = AppRoute.Contracts.ExperimentalRunState.Running; navFake.Revision = 2; navFake.Reason = "experimental_readback"; navPage.TestAutoRefresh().GetAwaiter().GetResult();
            if (navPage.TestAddress != "192.0.2.60" || !ReferenceEquals(retainedRule, navPage.TestFirstRuleControl) || !navPage.TestStatus.Contains("规则修订 1 已生效") || !navPage.TestStatus.Contains("下次启动")) throw new InvalidOperationException("cross-page refresh lost session");
            daily.TestNavigate("代理服务器"); if (navPage.TestAddress != "192.0.2.60" || !navPage.TestStatus.Contains("有未保存编辑")) throw new InvalidOperationException("cross-page draft lost");
            var modeFake = new ExperimentalChecks.PageFake(); var modePage = new ExperimentalPage(new ExperimentalClient(modeFake), () => BrokerAvailability.Running); var modeWindow = new MainWindow(false, false, modePage);
            modeWindow.StartInitialAsync(false).GetAwaiter().GetResult(); modePage.Start().GetAwaiter().GetResult();
            if (modeFake.LastStart is null || modeFake.LastStart.DurationSeconds is not null || modeFake.LastDurationWireKind != System.Text.Json.JsonValueKind.Null) throw new InvalidOperationException("daily continuous start invalid");
            modePage.Refresh().GetAwaiter().GetResult(); modePage.TestContinuous = false; if (!modePage.TestDurationEnabled || modePage.TestDuration != "120") throw new InvalidOperationException("timed mode invalid");
            modePage.Start().GetAwaiter().GetResult(); if (modeFake.LastStart?.DurationSeconds != 120) throw new InvalidOperationException("timed start invalid");
            var dev = new MainWindow(false, true); if (dev.TestCurrentPage != "仪表盘") throw new InvalidOperationException("development entry invalid");
            var main = new MainWindow(true);
            if (!main.TestStandardStatusVisible) throw new InvalidOperationException("dashboard status missing");
            main.TestNavigate("实验性IPv4 TCP"); if (main.TestStandardStatusVisible) throw new InvalidOperationException("production status shown in experimental page");
            main.TestNavigate("规则"); if (!main.TestStandardStatusVisible) throw new InvalidOperationException("production status not restored");
            var dailyPolling = new DailyPage(new RoutingClient(new DailyChecks.Fake()), () => BrokerAvailability.Running); dailyPolling.ConfigureDaily();
            var dailyHost = new Window { ShowInTaskbar = false, Content = dailyPolling }; dailyHost.Show(); Pump();
            if (!dailyPolling.TestPolling) throw new InvalidOperationException("v3 visible polling not started");
            dailyPolling.SelectSection("代理服务器"); Pump(); if (!dailyPolling.TestPolling) throw new InvalidOperationException("v3 cross-page polling stopped");
            dailyHost.WindowState = WindowState.Minimized; Pump(); if (dailyPolling.TestPolling) throw new InvalidOperationException("v3 minimized polling not stopped");
            dailyHost.WindowState = WindowState.Normal; Pump(); if (!dailyPolling.TestPolling) throw new InvalidOperationException("v3 restored polling not started");
            dailyHost.Hide(); Pump(); if (dailyPolling.TestPolling) throw new InvalidOperationException("v3 hidden polling not stopped"); dailyHost.Close();
            var focusFake = new DailyChecks.Fake(); var focusPage = new DailyPage(new RoutingClient(focusFake), () => BrokerAvailability.Running); var focusHost = new Window { ShowInTaskbar = false, Content = new ScrollViewer { Content = focusPage }, Width = 900, Height = 600 }; focusHost.Show(); focusHost.Activate(); Pump(); focusPage.Refresh().GetAwaiter().GetResult(); focusPage.SelectSection("代理服务器"); Pump(); focusPage.TestAddProxyFromUser(); Pump();
            var nameField = focusPage.TestLastProxyName;
            var protocol = focusPage.TestLastProxyKind;
            if (!nameField.IsKeyboardFocused) throw new InvalidOperationException("new proxy name focus");
            nameField.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            if (!protocol.IsKeyboardFocusWithin) throw new InvalidOperationException("new proxy tab order");
            var protocolPeer = new ComboBoxAutomationPeer(protocol);
            var dropdown = (IExpandCollapseProvider)protocolPeer.GetPattern(PatternInterface.ExpandCollapse);
            dropdown.Expand(); Pump();
            if (protocol.Template.FindName("Popup", protocol) is not Popup { IsOpen: true } popup ||
                protocol.ItemContainerGenerator.ContainerFromIndex(1) is not ComboBoxItem { IsVisible: true })
                throw new InvalidOperationException("proxy kind dropdown");
            var item = (ISelectionItemProvider)protocolPeer.GetChildren().OfType<SelectorItemAutomationPeer>().ElementAt(1).GetPattern(PatternInterface.SelectionItem);
            item.Select(); dropdown.Collapse(); Pump();
            if (popup.IsOpen || protocol.SelectedValue is not ExperimentalProxyKind.HttpConnect)
                throw new InvalidOperationException("proxy kind selection");
            protocol.SelectedValue = ExperimentalProxyKind.Socks5;
            focusPage.TestLastProxyName.Text = "保留名称"; focusPage.TestLastProxyAddress.Text = "Proxy-01.example.com"; focusPage.TestLastProxyPort.Text = "1080"; focusPage.TestFinishEditor(); Pump();
            focusPage.TestProxyLimit(0).IsChecked = true; focusPage.TestSave().GetAwaiter().GetResult(); Pump();
            if (!focusPage.TestProxyLimit(1).IsVisible || !focusPage.TestFormError.Contains("回环流量豁免") || focusPage.TestFormError.Contains("未匹配流量 Direct") || focusPage.TestLastProxyName.Text != "保留名称") throw new InvalidOperationException("missing acknowledgement guidance or draft");
            focusHost.Close();
            var proxyId = Guid.NewGuid(); var ruleId = Guid.NewGuid(); var runId = Guid.NewGuid();
            var focusConfig = new AppRoute.Contracts.DailyConfiguration { SchemaVersion = 3, Upstreams = [new() { Id = proxyId, Name = "代理", Kind = AppRoute.Contracts.ExperimentalProxyKind.Socks5, Ipv4 = "127.0.0.1", Port = 1080 }], Rules = [new() { Id = ruleId, Executable = @"C:\QA\focus.exe", Enabled = true, Action = AppRoute.Contracts.ExperimentalAction.Proxy, UpstreamId = proxyId }], Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true } };
            CheckAutoSave(focusConfig);
            var ruleFake = new DailyChecks.Fake { State = new() { State = AppRoute.Contracts.ExperimentalRunState.Running, RunId = runId, SavedRevision = 1, SavedConfiguration = focusConfig, ActiveSavedRevision = 1, ActiveConfiguration = focusConfig, NativeRevision = 1, ActivePublicationId = Guid.NewGuid(), ApplyPhase = AppRoute.Contracts.DailyApplyPhase.None } };
            var rulePage = new DailyPage(new RoutingClient(ruleFake), () => BrokerAvailability.Running); var ruleHost = new Window { ShowInTaskbar = false, Content = new ScrollViewer { Content = rulePage }, Width = 900, Height = 600 }; ruleHost.Show(); ruleHost.Activate(); Pump(); rulePage.Refresh().GetAwaiter().GetResult(); rulePage.SelectSection("应用规则"); rulePage.TestRename(proxyId, "代理 · 部门"); rulePage.TestExpandRule(ruleId); Pump(); if (!rulePage.TestRuleProxy(ruleId).SelectionBoxItem.ToString()!.Contains("代理 · 部门")) throw new InvalidOperationException("closed proxy choice name"); rulePage.TestSetAction(ruleId, AppRoute.Contracts.ExperimentalAction.Direct); rulePage.TestSetAction(ruleId, AppRoute.Contracts.ExperimentalAction.Proxy); Pump(); rulePage.TestApply().GetAwaiter().GetResult(); Pump();
            if (!rulePage.TestRuleProxy(ruleId).IsKeyboardFocused || rulePage.TestRuleProxy(ruleId).BorderBrush != DailyChrome.Danger || !rulePage.TestRuleHint(ruleId).Contains("请选择上游代理")) throw new InvalidOperationException("missing upstream focus and error border"); rulePage.TestRuleProxy(ruleId).MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next)); var focusedAfter = System.Windows.Input.Keyboard.FocusedElement; rulePage.TestAutoRefresh().GetAwaiter().GetResult(); if (!ReferenceEquals(focusedAfter, System.Windows.Input.Keyboard.FocusedElement)) throw new InvalidOperationException("refresh stole focus");
            rulePage.TestSelectUpstream(ruleId, proxyId);
            if (rulePage.TestRuleProxy(ruleId).BorderBrush == DailyChrome.Danger) throw new InvalidOperationException("valid upstream selection retained the error border");
            rulePage.TestCancelEditor(); if (rulePage.TestDraft().Rules.Single().UpstreamId != proxyId || rulePage.TestDraft().Upstreams.Single().Name != "代理 · 部门") throw new InvalidOperationException("editor cancel discarded earlier draft"); ruleHost.Close();
            var blockConfig = focusConfig with { Rules = [focusConfig.Rules[0] with { Action = AppRoute.Contracts.ExperimentalAction.Block, UpstreamId = null }] };
            var deleteFake = new DailyChecks.Fake { CommitSaves = true, State = new() { State = AppRoute.Contracts.ExperimentalRunState.Stopped, SavedRevision = 1, SavedConfiguration = blockConfig, ApplyPhase = AppRoute.Contracts.DailyApplyPhase.None } };
            var deletePage = new DailyPage(new RoutingClient(deleteFake), () => BrokerAvailability.Running); var deleteHost = new Window { ShowInTaskbar = false, Width = 900, Height = 600, Content = deletePage }; deleteHost.Show(); deleteHost.Activate(); Pump(); deletePage.Refresh().GetAwaiter().GetResult(); deletePage.SelectSection("代理服务器"); deletePage.TestOpenProxyEditor(proxyId); deletePage.TestLastProxyName.Text = "未提交的编辑"; deletePage.TestRequestDelete(); Pump();
            if (!deletePage.TestDeleteConfirmVisible || !deletePage.TestDeleteCancelFocused || !deletePage.TestDeleteCancelDefault || deleteFake.Mutations != 0) throw new InvalidOperationException("delete cancel initial focus"); deletePage.TestEditorEscape(); Pump(); if (deletePage.TestDeleteConfirmVisible || !deletePage.TestEditorDeleteFocused || deletePage.TestLastProxyName.Text != "未提交的编辑" || deleteFake.Mutations != 0) throw new InvalidOperationException("delete escape did not preserve editor"); deletePage.TestEditorEscape(); Pump(); if (deletePage.TestDraft().Upstreams.Single().Name != "代理") throw new InvalidOperationException("second escape did not close editor");
            deletePage.TestOpenProxyEditor(proxyId); deletePage.TestRequestDelete(); deletePage.TestConfirmDelete(); WaitForDispatcher(WaitForSave(() => !deletePage.TestDirty)); if (deleteFake.Mutations != 1 || deleteFake.LastSaved?.Upstreams.Count != 0) throw new InvalidOperationException("stopped proxy deletion did not save once");
            deletePage.SelectSection("应用规则"); deletePage.TestExpandRule(ruleId); deletePage.TestRequestDelete(); if (!deletePage.TestDeleteImpact.Contains("直连")) throw new InvalidOperationException("block deletion impact missing"); deletePage.TestCancelDelete(); if (!deletePage.TestEditorDeleteFocused) throw new InvalidOperationException("cancel did not restore delete focus"); deletePage.TestRequestDelete(); deletePage.TestConfirmDelete(); WaitForDispatcher(WaitForSave(() => !deletePage.TestDirty)); if (deleteFake.Mutations != 2 || deleteFake.LastSaved?.Rules.Count != 0) throw new InvalidOperationException("stopped rule deletion did not save once"); deleteHost.Close();
            var protectedFake = new DailyChecks.Fake { State = new() { State = AppRoute.Contracts.ExperimentalRunState.Running, RunId = runId, SavedRevision = 1, SavedConfiguration = focusConfig, ActiveSavedRevision = 1, ActiveConfiguration = focusConfig, NativeRevision = 1, ActivePublicationId = Guid.NewGuid(), ApplyPhase = AppRoute.Contracts.DailyApplyPhase.None } }; var protectedPage = new DailyPage(new RoutingClient(protectedFake), () => BrokerAvailability.Running); var protectedHost = new Window { ShowInTaskbar = false, Width = 900, Height = 600, Content = protectedPage }; protectedHost.Show(); protectedHost.Activate(); Pump(); protectedPage.Refresh().GetAwaiter().GetResult(); protectedPage.SelectSection("代理服务器"); protectedPage.TestOpenProxyEditor(proxyId); protectedPage.TestRequestDelete(); if (protectedPage.TestDeleteConfirmVisible || protectedFake.Mutations != 0) throw new InvalidOperationException("referenced proxy deletion allowed"); protectedPage.TestCancelEditor(); protectedHost.Close();
            var liveFake = new DailyChecks.Fake { State = protectedFake.State with { SavedConfiguration = blockConfig, ActiveConfiguration = blockConfig } }; var livePage = new DailyPage(new RoutingClient(liveFake), () => BrokerAvailability.Running); var liveHost = new Window { ShowInTaskbar = false, Width = 900, Height = 600, Content = livePage }; liveHost.Show(); liveHost.Activate(); Pump(); livePage.Refresh().GetAwaiter().GetResult(); livePage.SelectSection("应用规则"); livePage.TestExpandRule(ruleId); livePage.TestRequestDelete(); if (!livePage.TestDeleteImpact.Contains("暂存")) throw new InvalidOperationException("running deletion impact"); livePage.TestConfirmDelete(); if (!livePage.TestDirty || liveFake.Mutations != 0 || livePage.TestDraft().Rules.Count != 0) throw new InvalidOperationException("running deletion committed immediately"); liveHost.Close();
            var pollingFake = new ExperimentalChecks.PageFake(); var pollingPage = new ExperimentalPage(new ExperimentalClient(pollingFake), () => BrokerAvailability.Running);
            var pollingHost = new Window { ShowInTaskbar = false, Content = pollingPage }; pollingHost.Show(); Pump();
            if (!pollingPage.TestPolling) throw new InvalidOperationException("visible polling not started");
            pollingPage.Refresh().GetAwaiter().GetResult(); pollingPage.Start().GetAwaiter().GetResult();
            if (pollingFake.Reads != 2 || pollingFake.Mutations != 1) throw new InvalidOperationException("accepted start did not trigger read");
            pollingFake.State = AppRoute.Contracts.ExperimentalRunState.Running; pollingPage.Refresh().GetAwaiter().GetResult(); pollingPage.Stop().GetAwaiter().GetResult();
            if (pollingFake.Reads != 4 || pollingFake.Mutations != 2) throw new InvalidOperationException("accepted stop did not trigger read");
            pollingHost.WindowState = WindowState.Minimized; Pump(); if (pollingPage.TestPolling) throw new InvalidOperationException("minimized polling not stopped");
            pollingHost.WindowState = WindowState.Normal; Pump(); if (!pollingPage.TestPolling) throw new InvalidOperationException("restored polling not started");
            pollingHost.Hide(); Pump(); if (pollingPage.TestPolling) throw new InvalidOperationException("hidden polling not stopped"); pollingHost.Close();
            var trayWindow = new Window { ShowInTaskbar = false }; var simulatedIcon = new FakeIcon(); var routed = new StubTray();
            using (var controller = new TrayController(trayWindow, simulatedIcon, routed))
            {
                simulatedIcon.Start(); simulatedIcon.Stop(); if (routed.Starts != 0 || routed.Stops != 0) throw new InvalidOperationException("unavailable tray operation sent");
                simulatedIcon.OpenMenu(); if (routed.Reads != 1 || !simulatedIcon.Current.CanStart || simulatedIcon.Current.CanStop) throw new InvalidOperationException("tray readback invalid");
                simulatedIcon.Start(); if (routed.Starts != 1 || simulatedIcon.Current.CanStart || !simulatedIcon.Current.CanStop) throw new InvalidOperationException("tray start invalid");
                simulatedIcon.Start(); simulatedIcon.Stop(); simulatedIcon.Stop(); if (routed.Starts != 1 || routed.Stops != 1 || simulatedIcon.Current.CanStop) throw new InvalidOperationException("tray operation guard invalid");
            }
            var failedBackend = new DailyChecks.Fake { State = new() { State = ExperimentalRunState.Stopped, SavedRevision = 0, ApplyPhase = DailyApplyPhase.None, ReasonCode = "daily_driver_open_failed_1450" } };
            var failedPage = new DailyPage(new RoutingClient(failedBackend), () => BrokerAvailability.Running); failedPage.Refresh().GetAwaiter().GetResult();
            var failedWindow = new Window { ShowInTaskbar = false, Content = failedPage }; var failedIcon = new FakeIcon();
            using (var controller = new TrayController(failedWindow, failedIcon, failedPage))
            {
                failedWindow.Show(); failedIcon.Exit(); Pump();
                if (failedWindow.IsVisible || failedIcon.Disposals != 1 || failedBackend.Mutations != 0) throw new InvalidOperationException("driver failure blocked tray exit");
            }
            var window = new Window { ShowInTaskbar = false, Width = 200, Height = 100 }; var icon = new FakeIcon();
            using (var controller = new TrayController(window, icon))
            {
                window.Show(); var originalHandle = new WindowInteropHelper(window).Handle; window.WindowState = WindowState.Minimized; Pump();
                if (IsWindowVisible(originalHandle)) throw new InvalidOperationException("native window not hidden");
                if (window.IsVisible) throw new InvalidOperationException("minimize did not hide");
                icon.Open(); if (!window.IsVisible || window.WindowState != WindowState.Normal) throw new InvalidOperationException("restore failed"); AssertRestored(window, false); if (new WindowInteropHelper(window).Handle != originalHandle) throw new InvalidOperationException("window recreated");
                window.WindowState = WindowState.Maximized; window.WindowState = WindowState.Minimized;
                if (window.IsVisible) throw new InvalidOperationException("maximized minimize did not hide");
                icon.Open(); if (!window.IsVisible || window.WindowState != WindowState.Maximized) throw new InvalidOperationException("maximized restore failed"); AssertRestored(window, true);
                icon.Available = false; window.WindowState = WindowState.Minimized; Pump();
                if (!IsIconic(originalHandle)) throw new InvalidOperationException("fallback did not minimize native window");
                if (!window.IsVisible) throw new InvalidOperationException("no tray fallback failed");
                icon.Open(); icon.Exit(); if (icon.Disposals != 1) throw new InvalidOperationException("exit did not dispose");
            }
            if (icon.Disposals != 1) throw new InvalidOperationException("double disposal");
            var second = new Window { ShowInTaskbar = false }; var secondIcon = new FakeIcon(); using (var controller = new TrayController(second, secondIcon)) { second.Show(); second.Close(); if (secondIcon.Disposals != 1) throw new InvalidOperationException("close did not dispose"); }
            app.Shutdown(); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}


