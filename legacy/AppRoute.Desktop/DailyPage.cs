using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AppRoute.Contracts;
using Microsoft.Win32;
using Fluent = Wpf.Ui.Controls;

namespace AppRoute.Desktop;
internal sealed partial class DailyPage : Grid, IRoutingPage, IRoutingTray
{
    static readonly TimeSpan StopRefreshDelay = TimeSpan.FromSeconds(1);
    sealed record ProxyRow(Guid Id, TextBox Name, ComboBox Kind, TextBox Address, TextBox Port, UIElement Element, Button TestButton, TextBlock TestStatus, TextBlock TestDetail, Panel Editor, Button EditButton)
    {
        internal long EndpointGeneration;
        internal bool Testing;
        internal bool HasResult;
        internal Action UpdateRow = () => { };
    }
    sealed record RuleRow(Guid Id, TextBox Path, Fluent.ToggleSwitch Enabled, ComboBox Action, ComboBox Proxy, TextBlock Hint, UIElement Element, Panel Editor, Button EditButton) { internal string? PickedPath; internal Action UpdateRow = () => { }; }
    sealed record Choice(Guid Id, string Name, bool Duplicate = false) { public string Label => Duplicate ? Name + " · " + Id.ToString()[..8] : Name; public override string ToString() => Label; }
    sealed record KindOption(string Key, ExperimentalProxyKind Value) { public override string ToString() => Key; }
    sealed record ActionOption(ExperimentalAction Value, string Name) { public override string ToString() => Name; }
    static GridLength Star(double width) => new(width, GridUnitType.Star);
    static readonly GridLength[] ProxyColumns = [Star(1.15), Star(.8), Star(1.4), Star(.85), new(112)];
    static readonly GridLength[] RuleColumns = [Star(2.35), Star(1), Star(1.35), new(78), new(64)];
    readonly RoutingClient client; readonly Func<BrokerAvailability> availability;
    readonly List<ProxyRow> proxies = []; readonly List<RuleRow> rules = [];
    readonly StackPanel sections = new(), headerActions = new() { VerticalAlignment = VerticalAlignment.Center }, proxyList = new(), ruleList = new(), checks = new(), proxyChecks = new(), runSection = new(), proxySection = new(), ruleSection = new();
    readonly Expander proxyLimitEditor = new() { Header = "流量限制确认" }, ruleLimitEditor = new() { Header = "流量限制确认" };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
    readonly Fluent.Button failureToggle = DailyChrome.Button("查看详情", appearance: Fluent.ControlAppearance.Transparent);
    readonly TextBlock failureInfo = new() { TextWrapping = TextWrapping.Wrap, Foreground = DailyChrome.Muted, LineHeight = 22 };
    readonly Border failurePanel = new() { BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = DailyChrome.Line, Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
    readonly Border iconFrame = new() { Width = 44, Height = 44, CornerRadius = new CornerRadius(22), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
    (Guid? Run, uint Code)? expandedFailure;
    readonly TextBlock runTitle = new() { FontSize = 27, FontWeight = FontWeights.SemiBold }, runCount = new() { Foreground = Brushes.DimGray }, runIcon = new() { Text = "▷", FontSize = 23, Foreground = Brushes.DimGray, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    readonly TextBlock startHint = new() { TextWrapping = TextWrapping.Wrap }, proxyError = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkRed }, ruleError = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkRed };
    readonly TextBlock proxyNotice = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) }, ruleNotice = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
    readonly TextBlock proxyNoticeIcon = DailyChrome.Glyph("\uE946"), ruleNoticeIcon = DailyChrome.Glyph("\uE946");
    readonly TextBlock flowHint = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) };
    readonly TextBlock proxyCount = new() { Foreground = Brushes.DimGray }, ruleCount = new() { Foreground = Brushes.DimGray };
    readonly Button viewConnections;
    readonly Button saveProxy, saveRules, applyProxy, applyRules, start, stop, recheck;
    readonly Button checkProxy, checkRules;
    readonly Fluent.Button addProxy, addRule;
    readonly Fluent.Card proxyCommit, ruleCommit;
    readonly TextBlock ruleTotal = new() { Foreground = DailyChrome.Muted, Margin = new Thickness(0, 12, 0, 0) };
    DailyApplyAccepted? pendingApply; Guid? uncertainApplyRun; bool recoveryStopPending; long editVersion, submittedVersion;
    enum CommitState { None, Submitting, Accepted, Confirmed, Rejected, Unknown, Saved }
    CommitState commitState; Guid? commitRun; long? commitRevision; string? commitReason; bool checkingCommit, commitRechecked;
    readonly DailyConnectionsPage connections; readonly StackPanel settings = new();
    string selectedSection = "运行状态";
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    DailyRoutingState? state; Window? host; long generation; long? displayedRevision, testRevision; bool dirty, suppress, busy, polling, uncertain; string message = "正在读取服务状态。";
    public UIElement View => this;
    public UIElement HeaderActions => headerActions;
    public event Action<TrayRoutingState>? TrayStateChanged;
    public TrayRoutingState GetTrayState()
    {
        if (busy) return new("正在操作，等待确认", false, false);
        if (uncertain) return new("结果待确认，请打开窗口核查", false, CanRecoverStop);
        if (state is null || state.State == ExperimentalRunState.Unavailable) return new("服务不可用", false, false);
        bool stopped = state.State is ExperimentalRunState.Idle or ExperimentalRunState.Stopped;
        bool canStart = CanStart;
        bool canStop = state.RunId is not null && !stopped;
        string name = state.State switch { ExperimentalRunState.Idle => "空闲", ExperimentalRunState.Stopped => "已停止", ExperimentalRunState.Running => "运行中", ExperimentalRunState.Starting => "启动中", ExperimentalRunState.Stopping => "停止中", ExperimentalRunState.Unknown => "状态未知", _ => "服务状态待核查" };
        if (state.State == ExperimentalRunState.Running && state.NativeRevision is > 0 && state.ActiveSavedRevision is { } revision) name += $" · 已生效修订 {revision}";
        if (dirty) name += " · 有未保存编辑";
        return new(name, canStart, canStop);
    }
    public Task TrayRefresh() => Refresh();
    public Task TrayStart() => Start();
    public Task TrayStop() => Stop();
    internal DailyPage(RoutingClient client, Func<BrokerAvailability>? availability = null)
    {
        this.client = client; this.availability = availability ?? BrokerStatus.Query; connections = new(client, id => state?.ActiveConfiguration?.Upstreams.FirstOrDefault(p => p.Id == id)?.Name ?? state?.SavedConfiguration?.Upstreams.FirstOrDefault(p => p.Id == id)?.Name); Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/AppRoute.Desktop;component/DailyStyles.xaml", UriKind.Relative) });
        AutomationProperties.SetAutomationId(status, "WinfluxRoutingStatus");
        AutomationProperties.SetAutomationId(runSection, "WinfluxPageStatus"); AutomationProperties.SetAutomationId(proxySection, "WinfluxPageProxy"); AutomationProperties.SetAutomationId(ruleSection, "WinfluxPageRules");
        Children.Add(sections);
        sections.Children.Add(runSection); sections.Children.Add(proxySection); sections.Children.Add(ruleSection); sections.Children.Add(connections); sections.Children.Add(settings);
        var refresh = Button("刷新状态", async () => await Refresh()); AutomationProperties.SetAutomationId(refresh, "WinfluxV3Refresh");
        AutomationProperties.SetAutomationId(settings, "WinfluxPageSettings");
        var diagnostics = new StackPanel();
        var diagnosisTitle = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(refresh, Dock.Right); diagnosisTitle.Children.Add(refresh);
        diagnosisTitle.Children.Add(new TextBlock { Text = "诊断", Foreground = DailyChrome.Ink, FontWeight = FontWeights.SemiBold, FontSize = 19, VerticalAlignment = VerticalAlignment.Center });
        diagnostics.Children.Add(diagnosisTitle);
        var diagnosisSummary = new TextBlock { Foreground = DailyChrome.Muted, Margin = new Thickness(0, 0, 0, 8) };
        diagnosisSummary.SetBinding(TextBlock.TextProperty, new Binding(nameof(TextBlock.Text)) { Source = runTitle });
        diagnostics.Children.Add(diagnosisSummary);
        diagnostics.Children.Add(new Expander { Header = "运行详情", Content = status, Margin = new Thickness(0, 4, 0, 8) });
        diagnostics.Children.Add(new Expander { Header = "代理支持范围", Margin = new Thickness(0, 4, 0, 8), Content = new TextBlock { Text = "当前支持 IPv4 TCP 及无认证的 SOCKS5 和 HTTP CONNECT，不修改系统代理。连接页仅记录近期代理握手。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 4) } });
        diagnostics.Children.Add(new Expander { Header = "版本与驱动", Content = new TextBlock { Text = $"Winflux 版本 {typeof(DailyPage).Assembly.GetName().Version} · 服务协议 v3\n驱动状态无法单独确认。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) } });
        var settingsFrame = DailyChrome.Frame(diagnostics); settingsFrame.Padding = new Thickness(20); settings.Children.Add(settingsFrame);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center }; start = PrimaryButton("启动", async () => await Start()); stop = Button("停止", async () => await Stop()); recheck = Button("重新核查", async () => await Refresh()); AutomationProperties.SetAutomationId(start, "WinfluxV3Start"); AutomationProperties.SetAutomationId(stop, "WinfluxV3Stop"); actions.Children.Add(start); actions.Children.Add(stop); actions.Children.Add(recheck);
        AutomationProperties.SetAutomationId(failureToggle, "WinfluxV3FailureDetails");
        failureToggle.Foreground = DailyChrome.Blue;
        failureToggle.Margin = new Thickness(0, 0, 8, 0);
        failureToggle.Visibility = Visibility.Collapsed;
        failureToggle.Click += (_, _) =>
        {
            if (failureToggle.Visibility != Visibility.Visible || DriverOpenFailure(state) is not uint code) return;
            expandedFailure = expandedFailure.HasValue ? null : (state?.RunId, code);
            ShowFailureDetails(expandedFailure.HasValue);
        };
        actions.Children.Insert(0, failureToggle);
        var copy = new StackPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(runTitle); copy.Children.Add(runCount);
        AutomationProperties.SetAutomationId(startHint, "WinfluxV3StartHint"); copy.Children.Add(startHint);
        iconFrame.Child = runIcon;
        var panel = new DockPanel();
        DockPanel.SetDock(actions, Dock.Right); panel.Children.Add(actions);
        panel.Children.Add(iconFrame); panel.Children.Add(copy);
        failurePanel.Child = failureInfo;
        var runFrame = DailyChrome.Frame(new StackPanel { Children = { panel, failurePanel } }, DailyChrome.Subtle);
        runFrame.Padding = new Thickness(22); runSection.Children.Add(runFrame);
        AutomationProperties.SetAutomationId(flowHint, "WinfluxV3FlowHint"); flowHint.Visibility = Visibility.Collapsed; runSection.Children.Add(flowHint);
        var links = new StackPanel(); var proxyLink = QuickLink("代理服务器", "\uE950", proxyCount, () => Navigate("代理服务器")); AutomationProperties.SetAutomationId(proxyLink, "WinfluxV3FlowProxy"); links.Children.Add(proxyLink);
        links.Children.Add(new Border { Height = 1, Background = DailyChrome.Line });
        var rulesLink = QuickLink("应用规则", "\uE8FD", ruleCount, () => Navigate("应用规则")); AutomationProperties.SetAutomationId(rulesLink, "WinfluxV3FlowRules"); links.Children.Add(rulesLink);
        links.Children.Add(new Border { Height = 1, Background = DailyChrome.Line });
        viewConnections = QuickLink("连接记录", "\uE8AB", new TextBlock(), () => Navigate("连接")); AutomationProperties.SetAutomationId(viewConnections, "WinfluxV3FlowConnections"); links.Children.Add(viewConnections);
        var linkFrame = DailyChrome.Frame(links); linkFrame.Padding = new Thickness(8, 5, 8, 5); linkFrame.Margin = new Thickness(0, 18, 0, 0); runSection.Children.Add(linkFrame);
        addProxy = PrimaryButton("＋ 添加代理", AddProxyFromUser); AutomationProperties.SetAutomationId(addProxy, "WinfluxV3AddProxy");
        addRule = PrimaryButton("＋ 添加规则", AddRuleFromUser); AutomationProperties.SetAutomationId(addRule, "WinfluxV3AddRule");
        headerActions.Children.Add(addProxy); headerActions.Children.Add(addRule); headerActions.Children.Add(connections.Commands);
        saveProxy = Button("重试保存", async () => await Save(retry: true)); applyProxy = PrimaryButton("应用更改", async () => await ApplyDraft()); checkProxy = Button("重新核查", async () => await CheckCommit());
        saveRules = Button("重试保存", async () => await Save(retry: true)); applyRules = PrimaryButton("应用更改", async () => await ApplyDraft()); checkRules = Button("重新核查", async () => await CheckCommit());
        AutomationProperties.SetAutomationId(saveProxy, "WinfluxV3SaveProxy"); AutomationProperties.SetAutomationId(applyProxy, "WinfluxV3ApplyProxy");
        AutomationProperties.SetAutomationId(saveRules, "WinfluxV3SaveRules"); AutomationProperties.SetAutomationId(applyRules, "WinfluxV3ApplyRules");
        AutomationProperties.SetAutomationId(proxyError, "WinfluxV3ProxyError"); AutomationProperties.SetAutomationId(ruleError, "WinfluxV3RuleError");
        proxyCommit = CommitBar(proxyNotice, proxyNoticeIcon, saveProxy, applyProxy, checkProxy); ruleCommit = CommitBar(ruleNotice, ruleNoticeIcon, saveRules, applyRules, checkRules);
        proxySection.Children.Add(proxyCommit); proxySection.Children.Add(proxyError); proxySection.Children.Add(DailyChrome.Table(this, proxyList, ProxyColumns, "名称", "协议", "地址", "测试结果", "操作"));
        ruleSection.Children.Add(ruleCommit); ruleSection.Children.Add(ruleError); ruleSection.Children.Add(DailyChrome.Table(this, ruleList, RuleColumns, "应用", "动作", "代理", "启用", "操作")); ruleSection.Children.Add(ruleTotal);
        proxyLimitEditor.Content = proxyChecks; proxySection.Children.Add(proxyLimitEditor); ruleLimitEditor.Content = checks; ruleSection.Children.Add(ruleLimitEditor);
#if WINFLUX_ATTRIBUTED
        foreach (string text in new[] { "未匹配流量和 Direct 规则的所有协议直连", "回环流量豁免", "Proxy 和 Block 规则的非 TCP 流量阻止", "Proxy 和 Block 规则的 IPv6 流量阻止", "尚未实现私有网络绕过" })
#else
        foreach (string text in new[] { "未匹配流量 Direct", "回环流量豁免", "匹配的非 TCP 流量阻止", "Proxy 规则的 IPv6 流量阻止", "尚未实现私有网络绕过" })
#endif
        { var cb = new CheckBox { Content = text, Margin = new Thickness(0, 5, 0, 5) }; cb.Checked += (_, _) => Changed(); cb.Unchecked += (_, _) => Changed(); checks.Children.Add(cb); var mirror = new CheckBox { Content = text, Margin = new Thickness(0, 5, 0, 5) }; AutomationProperties.SetAutomationId(mirror, "WinfluxV3ProxyLimit" + checks.Children.Count); mirror.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(CheckBox.IsChecked)) { Source = cb, Mode = BindingMode.TwoWay }); proxyChecks.Children.Add(mirror); }
        timer.Tick += async (_, _) => { await AutoRefresh(); if (selectedSection == "连接") await connections.Refresh(); }; IsVisibleChanged += (_, _) => UpdatePolling();
        saveTimer.Tick += async (_, _) => { saveTimer.Stop(); await Save(); };
        Loaded += (_, _) =>
        {
            host = Window.GetWindow(this);
            if (host is not null) host.StateChanged += HostStateChanged;
            if (host is MainWindow main) main.Closing += SaveOnClose;
            UpdatePolling();
        };
        Unloaded += (_, _) =>
        {
            if (host is not null) host.StateChanged -= HostStateChanged;
            if (host is MainWindow main) main.Closing -= SaveOnClose;
            host = null; generation++; timer.Stop(); saveTimer.Stop();
        };
        SetFormError(""); SelectSection(selectedSection); UpdateStatus(message); UpdateButtons();
    }
    static Fluent.Button Button(string label, Action action) => DailyChrome.Button(label, action);
    static Fluent.Button PrimaryButton(string label, Action action) => DailyChrome.Button(label, action, Fluent.ControlAppearance.Primary);
    static Button QuickLink(string label, string symbol, TextBlock count, Action action)
    {
        var layout = new DockPanel();
        var arrow = new TextBlock { Text = "›", Foreground = DailyChrome.Muted, Margin = new Thickness(15, 0, 0, 0) };
        var glyph = DailyChrome.Glyph(symbol); glyph.Margin = new Thickness(0, 0, 13, 0);
        DockPanel.SetDock(arrow, Dock.Right); DockPanel.SetDock(count, Dock.Right);
        layout.Children.Add(arrow); layout.Children.Add(count); layout.Children.Add(glyph); layout.Children.Add(DailyChrome.Cell(label, true));
        var button = DailyChrome.Button(label, action, Fluent.ControlAppearance.Transparent);
        button.Content = layout; button.BorderThickness = new Thickness(0);
        AutomationProperties.SetName(button, label); button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch; button.MinHeight = 50;
        return button;
    }
    Fluent.Card CommitBar(TextBlock notice, TextBlock icon, Button save, Button apply, Button check)
    {
        var bar = new DockPanel { LastChildFill = true };
        foreach (var button in new[] { save, apply, check }) { DockPanel.SetDock(button, Dock.Right); bar.Children.Add(button); }
        icon.Margin = new Thickness(0, 0, 10, 0); DockPanel.SetDock(icon, Dock.Left); bar.Children.Add(icon);
        notice.Margin = new Thickness(0, 0, 12, 0); notice.VerticalAlignment = VerticalAlignment.Center; notice.Focusable = true;
        bar.Children.Add(notice);
        var frame = DailyChrome.Frame(bar, DailyChrome.Subtle); frame.Padding = new Thickness(14, 9, 12, 9); frame.Margin = new Thickness(0, 0, 0, 12);
        return frame;
    }
    static TextBox Field(string value) => new() { Text = value, Padding = new Thickness(8, 4, 8, 4), VerticalContentAlignment = VerticalAlignment.Center };
    void Navigate(string section) { if (Window.GetWindow(this) is MainWindow window) window.NavigateDaily(section); else SelectSection(section); UpdateLayout(); (section == "代理服务器" ? (UIElement)proxySection : section == "连接" ? connections : ruleSection).MoveFocus(new TraversalRequest(FocusNavigationDirection.First)); }
    static void FocusField(FrameworkElement field) { field.BringIntoView(); Keyboard.Focus(field); }
    public void ConfigureDaily() => SelectSection("运行状态");
    public void SelectSection(string section)
    {
        if (selectedSection != section && section == "连接") _ = connections.Refresh();
        selectedSection = section;
        runSection.Visibility = section == "运行状态" ? Visibility.Visible : Visibility.Collapsed;
        proxySection.Visibility = addProxy.Visibility = section == "代理服务器" ? Visibility.Visible : Visibility.Collapsed;
        ruleSection.Visibility = addRule.Visibility = section == "应用规则" ? Visibility.Visible : Visibility.Collapsed;
        connections.Visibility = connections.Commands.Visibility = section == "连接" ? Visibility.Visible : Visibility.Collapsed;
        settings.Visibility = section == "设置" ? Visibility.Visible : Visibility.Collapsed;
    }
    bool CanPoll => IsVisible && host is not null && host.WindowState != WindowState.Minimized;
    void HostStateChanged(object? sender, EventArgs e) => UpdatePolling();
    void UpdatePolling() { generation++; if (CanPoll) timer.Start(); else timer.Stop(); }
    void Changed()
    {
        if (suppress) return;
        if (commitState is CommitState.Confirmed or CommitState.Saved) { commitState = CommitState.None; commitRevision = null; }
        if (!dirty) draftBaseRevision = displayedRevision ?? (state?.SavedRevision == 0 ? 0 : draftBaseRevision);
        editVersion++; dirty = true;
        if (ruleError.Text.Length > 0 || proxyError.Text.Length > 0)
        {
            if (state?.State == ExperimentalRunState.Running)
            {
                try { Draft(); SetFormError(""); }
                catch (InvalidDataException ex) { SetFormError("请检查配置：" + ex.Message); }
            }
            else SetFormError("");
        }
        UpdateStatus(message); UpdateButtons(); QueueAutoSave();
    }
    void UpdateStatus(string value)
    {
        message = value;
        status.Text = (dirty ? value.Replace("应用已确认", "上次应用已确认") : value) + (dirty ? " · 有未保存编辑" : "");
        status.Foreground = value.StartsWith("运行中", StringComparison.Ordinal) && !uncertain && pendingApply is null
            ? DailyChrome.Success : DailyChrome.Ink;
        string notice;
        if (commitState == CommitState.Submitting) notice = "正在提交更改\n正在等待服务响应。";
        else if (commitState == CommitState.Accepted) notice = "等待生效确认\n服务已受理，正在核对生效状态。";
        else if (commitState == CommitState.Confirmed) notice = state is { State: ExperimentalRunState.Running, RunId: { } run, ActiveSavedRevision: { } revision } && run == commitRun && revision == commitRevision
            ? $"更改已生效\n修订 {commitRevision} · 新连接使用新规则。" + (dirty ? " 另有更改待应用。" : "")
            : $"上次更改已生效\n已确认修订 {commitRevision}。请核查当前状态。";
        else if (commitState == CommitState.Rejected) notice = "应用被拒绝\n更改已保留。" + (commitReason switch
        {
            "revision_conflict" => "配置已变化，请先重新核查。",
            "online_apply_unvalidated" => "当前环境尚未开放在线应用，可停止后保存。",
            _ => "请检查配置与服务状态。"
        }) + (state?.RunId == commitRun && state?.ActiveSavedRevision is { } active ? $" 当前生效：修订 {active}。" : "");
        else if (commitState == CommitState.Unknown) notice = pendingApply is null ? "应用结果待确认\n暂时无法确认生效状态。更改已保留。" : "应用结果待确认\n服务已受理，暂时无法确认生效状态。更改已保留。";
        else if (commitState == CommitState.Saved && !dirty) notice = "已保存，启动后使用。";
        else if (dirty && state?.State != ExperimentalRunState.Running && pendingApply is null && uncertainApplyRun is null)
            notice = saving ? "正在保存…" : saveIssue ?? (SaveReady && ruleError.Text.Length == 0 ? "等待自动保存…" : "有未保存更改");
        else notice = dirty ? "有未应用更改" + (state?.ActiveSavedRevision is { } active ? $"\n当前生效：修订 {active}" : "") : "";
        bool resolved = commitState is CommitState.Confirmed or CommitState.Saved;
        bool needsAttention = commitState is CommitState.Rejected or CommitState.Unknown;
        proxyNoticeIcon.Text = ruleNoticeIcon.Text = resolved ? "\uE73E" : needsAttention ? "\uE7BA" : "\uE946";
        proxyNoticeIcon.Foreground = ruleNoticeIcon.Foreground = resolved ? DailyChrome.Success : needsAttention ? DailyChrome.Danger : DailyChrome.Blue;
        RenderCommitNotice(proxyNotice, notice);
        RenderCommitNotice(ruleNotice, notice);
    }
    static void RenderCommitNotice(TextBlock control, string text)
    {
        if (AutomationProperties.GetName(control) == text) return;
        AutomationProperties.SetName(control, text);
        control.Inlines.Clear();
        var lines = text.Split('\n', 2);
        control.Inlines.Add(new Run(lines[0]) { FontWeight = FontWeights.SemiBold, Foreground = DailyChrome.Ink });
        if (lines.Length > 1) control.Inlines.Add(new Run("\n" + lines[1]) { Foreground = DailyChrome.Muted });
    }
    void NotifyTray() => TrayStateChanged?.Invoke(GetTrayState());
    bool CanRecoverStop => uncertain && !recoveryStopPending && uncertainApplyRun is { } run && state?.RunId == run && state.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped or ExperimentalRunState.Unavailable);
    bool CanStart => editorLayer is null && !uncertain && state is { State: ExperimentalRunState.Idle or ExperimentalRunState.Stopped, SavedRevision: > 0, SavedConfiguration: { } config } && !dirty && config.Rules.Any(r => r.Enabled);
    void ShowFailureDetails(bool expand)
    {
        failurePanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        failureToggle.Content = expand ? "收起详情" : "查看详情";
    }
    static uint? DriverOpenFailure(DailyRoutingState? value)
    {
        const string prefix = "daily_driver_open_failed_";
        if (value?.State != ExperimentalRunState.Stopped || value.ReasonCode is not { } reason || !reason.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string suffix = reason[prefix.Length..];
        if (suffix.Length is 0 or > 10 || suffix.Any(c => c is < '0' or > '9') || !uint.TryParse(suffix, out uint code)) return null;
        return code;
    }
    void UpdateFailureDetails(uint? code)
    {
        (Guid? Run, uint Code)? next = code is uint error ? (state?.RunId, error) : null;
        // Refresh temporarily clears state. Hide the panel until a matching result returns.
        if (state is not null || !busy)
            if (expandedFailure != next) expandedFailure = null;
        ShowFailureDetails(next.HasValue && next == expandedFailure);
        failureToggle.Visibility = code.HasValue ? Visibility.Visible : Visibility.Collapsed;
        runCount.Visibility = code.HasValue ? Visibility.Collapsed : Visibility.Visible;
        failureInfo.Text = code.HasValue
            ? $"错误码 {code} · WinDivert64.sys\n请在安全软件的拦截记录中查找这个驱动。处理后可重试，期间仍可编辑规则和测试代理。"
            : "";
        bool running = state?.State == ExperimentalRunState.Running && !uncertain && pendingApply is null;
        iconFrame.Background = code.HasValue ? DailyChrome.WarningSurface : DailyChrome.Selection;
        runIcon.Text = code.HasValue ? "!" : running ? "✓" : "▷";
        runIcon.Foreground = code.HasValue ? DailyChrome.Warning : running ? DailyChrome.Success : Brushes.DimGray;
        runIcon.FontWeight = code.HasValue ? FontWeights.Bold : FontWeights.Normal;
        startHint.Foreground = code.HasValue ? DailyChrome.Ink : DailyChrome.Muted;
        startHint.Margin = code.HasValue ? new Thickness(0, 4, 0, 0) : default;
    }
    void UpdateButtons()
    {
        bool proxySubmitFocused = ReferenceEquals(Keyboard.FocusedElement, applyProxy) || ReferenceEquals(Keyboard.FocusedElement, checkProxy);
        bool ruleSubmitFocused = ReferenceEquals(Keyboard.FocusedElement, applyRules) || ReferenceEquals(Keyboard.FocusedElement, checkRules);
        bool valid = !uncertain && state is not null && state.State != ExperimentalRunState.Unavailable;
        bool stopped = state?.State is ExperimentalRunState.Idle or ExperimentalRunState.Stopped;
        connections.SetRouting(uncertain || pendingApply is not null ? null : state?.State, state?.RunId);
        runTitle.Text = uncertain || pendingApply is not null || state is null && (message.Contains("已接受") || message.Contains("已受理")) ? "待确认" : state?.State switch { ExperimentalRunState.Running => "运行中", ExperimentalRunState.Idle or ExperimentalRunState.Stopped => "已停止", ExperimentalRunState.Starting => "启动中", ExperimentalRunState.Stopping => "停止中", ExperimentalRunState.Unknown => "状态未知", _ => "服务不可用" };
        var displayConfig = state?.State == ExperimentalRunState.Running ? state.ActiveConfiguration : state?.SavedConfiguration; runCount.Text = displayConfig is null ? "请核查服务状态" : $"{displayConfig.Upstreams.Count} 个代理 · {displayConfig.Rules.Count(r => r.Enabled)} 条启用规则";
        proxyCount.Text = displayConfig is null ? "" : $"{displayConfig.Upstreams.Count} 个代理"; ruleCount.Text = displayConfig is null ? "" : $"{displayConfig.Rules.Count} 条规则";
        var applying = state?.State == ExperimentalRunState.Running || pendingApply is not null || uncertainApplyRun is not null;
        proxyCommit.Visibility = ruleCommit.Visibility = dirty || commitState != CommitState.None ? Visibility.Visible : Visibility.Collapsed;
        saveProxy.Visibility = saveRules.Visibility = dirty && !applying && saveIssue is not null ? Visibility.Visible : Visibility.Collapsed;
        bool checkNeeded = commitState == CommitState.Unknown || commitState == CommitState.Rejected && !commitRechecked && (commitReason == "revision_conflict" || state is null || state.State == ExperimentalRunState.Unavailable);
        checkProxy.Visibility = checkRules.Visibility = checkNeeded ? Visibility.Visible : Visibility.Collapsed;
        checkProxy.Content = checkRules.Content = checkingCommit ? "核查中…" : "重新核查"; checkProxy.IsEnabled = checkRules.IsEnabled = !checkingCommit && !busy;
        applyProxy.Visibility = applyRules.Visibility = dirty && applying && !checkNeeded && commitState is not (CommitState.Submitting or CommitState.Accepted) ? Visibility.Visible : Visibility.Collapsed;
        saveProxy.IsEnabled = saveRules.IsEnabled = SaveReady && saveIssue is not null && unconfirmedSave is null;
        applyProxy.IsEnabled = applyRules.IsEnabled = dirty && valid && pendingApply is null && state is { State: ExperimentalRunState.Running, RunId: not null, ActiveSavedRevision: not null, ActivePublicationId: not null } && state.ApplyPhase is not (DailyApplyPhase.Applying or DailyApplyPhase.Unknown);
        addProxy.Appearance = addRule.Appearance = applyProxy.IsEnabled && applyProxy.Visibility == Visibility.Visible ? Fluent.ControlAppearance.Secondary : Fluent.ControlAppearance.Primary;
        bool missingLimits = checks.Children.Cast<CheckBox>().Any(check => check.IsChecked != true);
        proxyLimitEditor.Visibility = dirty && (missingLimits || proxyLimitEditor.IsExpanded) ? Visibility.Visible : Visibility.Collapsed;
        ruleLimitEditor.Visibility = dirty && (missingLimits || ruleLimitEditor.IsExpanded) ? Visibility.Visible : Visibility.Collapsed;
        ruleTotal.Text = $"{rules.Count} 条规则";
        start.IsEnabled = CanStart;
        uint? driverFailure = !uncertain && pendingApply is null ? DriverOpenFailure(state) : null;
        UpdateFailureDetails(driverFailure);
        start.Content = driverFailure is null ? "启动" : "重试启动";
        string startMessage = state is { State: ExperimentalRunState.Unknown, ReasonCode: "daily_stop_unverified" } ? "停止未确认，请重新核查。"
            : uncertain || pendingApply is not null || state is null && (message.Contains("已接受") || message.Contains("已受理")) ? "操作待确认，请重新核查。"
            : state is null || state.State == ExperimentalRunState.Unavailable ? "请先刷新并确认服务可用。"
            : dirty ? stopped ? saveIssue ?? (ruleError.Text.Length > 0 ? "请完成代理或规则页上提示的事项，配置将自动保存。" : "等待配置自动保存。") : "有未应用更改，可到代理或规则页查看。"
            : !stopped ? "运行状态以服务读回为准。"
            : state.SavedConfiguration is null || state.SavedRevision == 0 ? "请先添加代理或应用规则。"
            : !state.SavedConfiguration.Rules.Any(r => r.Enabled) ? "请前往应用规则添加或启用至少一条规则。" : "";
        startHint.Text = driverFailure.HasValue
            ? "网络驱动加载失败，未开始分流。应用可能直接联网。" + (startMessage.Length == 0 ? "" : "\n" + startMessage)
            : startMessage;
        flowHint.Text = uncertain || state?.State == ExperimentalRunState.Unknown || pendingApply is not null ? "操作或运行状态待确认，请先刷新核查。" : state is null || state.State == ExperimentalRunState.Unavailable ? "请先确认服务可用；可继续查看各页面。" : state.State == ExperimentalRunState.Running ? "运行已读回；可查看近期连接核对线路。" : !stopped ? "等待服务确认运行状态。" : dirty ? "完成编辑后自动保存；直连和阻止不需要代理。" : CanStart ? "已具备启动条件；代理测试可按需进行。" : "可先添加并测试代理，或直接为应用选择直连、阻止。";
        viewConnections.Visibility = Visibility.Visible;
        stop.IsEnabled = CanRecoverStop || valid && state!.RunId is not null && state.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped);
        start.Visibility = stopped ? Visibility.Visible : Visibility.Collapsed; stop.Visibility = !stopped && state?.RunId is not null ? Visibility.Visible : Visibility.Collapsed; startHint.Visibility = driverFailure is not null || dirty || uncertain || state is null || state.State is ExperimentalRunState.Unknown or ExperimentalRunState.Unavailable || stopped && !CanStart ? Visibility.Visible : Visibility.Collapsed;
        recheck.Visibility = uncertain || pendingApply is not null || state is null || state.State is ExperimentalRunState.Unknown or ExperimentalRunState.Unavailable ? Visibility.Visible : Visibility.Collapsed;
        foreach (var row in proxies) UpdateTestButton(row);
        if (proxySubmitFocused && ((!applyProxy.IsEnabled || applyProxy.Visibility != Visibility.Visible) && (!checkProxy.IsEnabled || checkProxy.Visibility != Visibility.Visible))) FocusField(proxyNotice);
        if (ruleSubmitFocused && ((!applyRules.IsEnabled || applyRules.Visibility != Visibility.Visible) && (!checkRules.IsEnabled || checkRules.Visibility != Visibility.Visible))) FocusField(ruleNotice);
        NotifyTray();
    }
    async Task CheckCommit()
    {
        if (checkingCommit || busy) return; checkingCommit = true; UpdateButtons();
        try
        {
            await Busy(async () =>
            {
                try
                {
                    var current = await client.Send<DailyRoutingState>(DailyRoutingProtocol.GetState, new DailyGetStatePayload());
                    if (commitState == CommitState.Rejected && current.RunId == commitRun && current.State == ExperimentalRunState.Running) commitRechecked = true;
                    Apply(current);
                }
                catch { ShowUnreachableState(); }
            }, lockView: false);
        }
        finally { checkingCommit = false; UpdateStatus(message); UpdateButtons(); }
    }
    async Task Busy(Func<Task> task, bool lockView = true) { if (busy) return; busy = true; generation++; NotifyTray(); if (lockView) IsEnabled = headerActions.IsEnabled = false; try { await task(); } catch (RoutingServiceException ex) when (ex.Code is "invalid_request" or "revision_conflict" or "run_conflict" or "unauthorized" or "unsupported_version" or "unavailable" or "empty_policy_unsupported") { uncertain = false; state = null; UpdateStatus("服务拒绝请求：" + ex.Message + "。编辑已保留，请刷新状态。"); } catch (Exception ex) { UpdateStatus("操作未确认：" + ex.Message + "。请刷新并核查。"); } finally { if (lockView) IsEnabled = headerActions.IsEnabled = true; busy = false; UpdateButtons(); QueueAutoSave(); } }
    BrokerAvailability SafeAvailability() { try { return availability(); } catch { return BrokerAvailability.Other; } }
    string OfflineMessage() => SafeAvailability() switch { BrokerAvailability.NotInstalled => "v3 服务未安装，请检查安装。未切换到旧服务。", BrokerAvailability.Stopped => "v3 服务已停止，请启动服务后刷新。未切换到旧服务。", _ => "v3 服务不可用或身份无法验证，请检查服务后刷新。未切换到旧服务。" };
    void ShowUnreachableState()
    {
        state = null; displayedRevision = null; InvalidateTests(); testRevision = null;
        if (pendingApply is not null) commitState = CommitState.Unknown;
        UpdateStatus(OfflineMessage()); UpdateButtons();
    }
    public Task Refresh() => Busy(async () => { state = null; UpdateButtons(); if (SafeAvailability() is BrokerAvailability.Stopped or BrokerAvailability.NotInstalled) { ShowUnreachableState(); return; } try { var s = await client.Send<DailyRoutingState>(DailyRoutingProtocol.GetState, new DailyGetStatePayload()); Apply(s); } catch { ShowUnreachableState(); } });
    async Task AutoRefresh(bool requireVisible = true)
    {
        if ((requireVisible && !CanPoll) || busy || polling) return; polling = true; long observed = generation;
        try { if (SafeAvailability() is BrokerAvailability.Stopped or BrokerAvailability.NotInstalled) { if (observed == generation && !busy && (!requireVisible || CanPoll)) ShowUnreachableState(); return; } var s = await client.Send<DailyRoutingState>(DailyRoutingProtocol.GetState, new DailyGetStatePayload()); if (observed == generation && !busy && (!requireVisible || CanPoll)) Apply(s); }
        catch { if (observed == generation && !busy && (!requireVisible || CanPoll)) ShowUnreachableState(); }
        finally { polling = false; }
    }
    void Apply(DailyRoutingState s, bool recheckingStop = false)
    {
        if (uncertainApplyRun is { } uncertainRun && s.RunId == uncertainRun && s.State == ExperimentalRunState.Stopped) { uncertainApplyRun = null; recoveryStopPending = false; uncertain = false; }
        if (commitRun is { } ended && s.RunId == ended && s.State == ExperimentalRunState.Stopped) { pendingApply = null; commitRun = null; commitState = CommitState.None; }
        if (commitState == CommitState.Saved && s.State == ExperimentalRunState.Running) { commitState = CommitState.None; commitRevision = null; }
        if (pendingApply is { } pending && s.RunId == pending.RunId && s.ApplyOperationId == pending.OperationId && s.SavedRevision == pending.SavedRevision)
        {
            if (s.ApplyPhase == DailyApplyPhase.Confirmed && s.ActiveSavedRevision == pending.SavedRevision) { if (editVersion == submittedVersion) dirty = false; draftBaseRevision = s.SavedRevision; commitState = CommitState.Confirmed; commitRevision = pending.SavedRevision; pendingApply = null; }
            else if (s.ApplyPhase == DailyApplyPhase.Rejected) { draftBaseRevision = s.SavedRevision; commitState = CommitState.Rejected; commitReason = s.ReasonCode; pendingApply = null; }
            else commitState = s.ApplyPhase == DailyApplyPhase.Applying ? CommitState.Accepted : CommitState.Unknown;
        }
        else if (pendingApply is not null) commitState = CommitState.Unknown;
        ReconcileAutoSave(s);
        if (testRevision != s.SavedRevision || s.State == ExperimentalRunState.Unavailable) { InvalidateTests(); testRevision = s.State == ExperimentalRunState.Unavailable ? null : s.SavedRevision; }
        state = s; if (s.State == ExperimentalRunState.Unavailable || s.SavedConfiguration is null) displayedRevision = null;
        connections.RefreshNames();
        if (editorLayer is null && !dirty && !uncertain && s.SavedConfiguration is not null && displayedRevision != s.SavedRevision) { Load(s.SavedConfiguration); draftBaseRevision = displayedRevision = s.SavedRevision; }
        foreach (var row in rules) UpdateRuleHint(row);
        string label = s.ApplyPhase == DailyApplyPhase.Applying ? "正在应用，等待确认" : s.State switch { ExperimentalRunState.Idle => "空闲", ExperimentalRunState.Stopped => "已停止", ExperimentalRunState.Starting => "启动中", ExperimentalRunState.Stopping => "停止中", ExperimentalRunState.Running => "运行中", ExperimentalRunState.Unknown => "状态未知", ExperimentalRunState.Faulted => "故障", _ => "不可用" };
        string text = $"{label} · 已保存修订 {s.SavedRevision}";
        if (!uncertain && pendingApply is null && s.State == ExperimentalRunState.Running && s.NativeRevision is > 0 && s.ActiveSavedRevision is { } active) { text += $" · 规则修订 {active} 已生效"; if (s.SavedRevision > active) text += " · 已保存修订待应用"; }
        if (s.RunId is { } id) text += $" · 运行 {id}";
        if (s.State == ExperimentalRunState.Unknown) text += " · 请先核查；当前生效配置无法确认。";
        if (s.ApplyPhase == DailyApplyPhase.Confirmed && pendingApply is null && !uncertain) text += " · 应用已确认；新连接使用新规则，本次运行已建立连接继续使用原线路。";
        if (s.ApplyPhase == DailyApplyPhase.Rejected && pendingApply is null && !uncertain) text += " · 应用被拒绝，原生效配置保留；请检查草稿。";
        if (s.ApplyPhase == DailyApplyPhase.Unknown || pendingApply is not null && s.ApplyOperationId != pendingApply.OperationId) text += " · 应用结果未知，请刷新核查。";
        if (!string.IsNullOrEmpty(s.ReasonCode)) { string phase = ExperimentalPage.PhaseLabel(s.ReasonCode); if (phase.Length > 0) text += " · " + phase; }
        if (uncertain) text += " · 上次操作结果待确认，请核查后再操作。";
        if (recheckingStop) text += " · 即将自动复查停止状态。";
        UpdateStatus(text); UpdateButtons(); QueueAutoSave();
    }
    void Load(DailyConfiguration c)
    {
        suppress = true; try { proxies.Clear(); rules.Clear(); proxyList.Children.Clear(); ruleList.Children.Clear(); foreach (var u in c.Upstreams) AddProxy(u); foreach (var r in c.Rules) AddRule(r); foreach (CheckBox b in checks.Children) b.IsChecked = true; proxyLimitEditor.IsExpanded = ruleLimitEditor.IsExpanded = false; } finally { suppress = false; }
    }
    ProxyRow AddProxy(DailyUpstream? source = null, bool provisional = false)
    {
        var name = Field(source?.Name ?? "");
        var kind = new ComboBox
        {
            ItemsSource = new[] { new KindOption("SOCKS5", ExperimentalProxyKind.Socks5), new KindOption("HTTP CONNECT", ExperimentalProxyKind.HttpConnect) },
            DisplayMemberPath = "Key", SelectedValuePath = "Value", SelectedValue = source?.Kind ?? ExperimentalProxyKind.Socks5
        };
        var address = Field(source?.Ipv4 ?? "");
        var port = Field(source?.Port.ToString() ?? "");
        var id = source?.Id ?? Guid.NewGuid();
        string automation = "WinfluxV3Proxy_" + id.ToString("N");
        AutomationProperties.SetAutomationId(name, automation + "_Name");
        AutomationProperties.SetAutomationId(address, automation + "_Ipv4");
        AutomationProperties.SetName(name, "代理名称"); AutomationProperties.SetName(kind, "代理协议");
        AutomationProperties.SetName(address, "代理地址，IPv4 或域名"); AutomationProperties.SetName(port, "代理端口");

        var header = DailyChrome.Columns(ProxyColumns);
        var nameCell = DailyChrome.Cell(strong: true);
        var protocolCell = DailyChrome.Cell();
        var addressCell = DailyChrome.Cell();
        var result = DailyChrome.Cell("尚未测试");
        result.Foreground = DailyChrome.Muted;
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = DailyChrome.Muted, Visibility = Visibility.Collapsed, Margin = new Thickness(14, 0, 14, 4) };
        AutomationProperties.SetAutomationId(result, automation + "_TestStatus");
        AutomationProperties.SetAutomationId(detail, automation + "_TestDetail");
        DailyChrome.Put(header, 0, nameCell); DailyChrome.Put(header, 1, protocolCell); DailyChrome.Put(header, 2, addressCell); DailyChrome.Put(header, 3, result);
        var editor = new StackPanel();
        editor.Children.Add(Labeled("名称", name)); editor.Children.Add(Labeled("协议", kind));
        editor.Children.Add(Labeled("地址（IPv4 或域名）", address)); editor.Children.Add(Labeled("端口", port));
        ProxyRow? record = null;
        var test = Button("测试", async () => await TestUpstream(record!));
        AutomationProperties.SetAutomationId(test, automation + "_Test");
        var edit = EditButton(automation, () => OpenProxyEditor(record!, false));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        test.Margin = new Thickness(0, 0, 7, 0); actions.Children.Add(test); actions.Children.Add(edit); DailyChrome.Put(header, 4, actions);
        var cells = new StackPanel();
        header.MinHeight = 46;
        cells.Children.Add(header); cells.Children.Add(detail);
        var card = DailyChrome.TableRow(cells);
        record = new ProxyRow(id, name, kind, address, port, card, test, result, detail, editor, edit);
        void UpdateRow()
        {
            nameCell.Text = string.IsNullOrWhiteSpace(name.Text) ? "新代理" : name.Text;
            nameCell.ToolTip = nameCell.Text;
            protocolCell.Text = kind.SelectedValue is ExperimentalProxyKind.HttpConnect ? "HTTP" : "SOCKS5";
            addressCell.Text = $"{address.Text}:{port.Text}"; addressCell.ToolTip = addressCell.Text;
            AutomationProperties.SetName(edit, "编辑 " + nameCell.Text);
        }
        void ChangedFields(bool endpoint)
        {
            if (editingRow == card) return;
            UpdateRow();
            if (endpoint) InvalidateTest(record); else RefreshChoices();
            Changed();
        }
        name.TextChanged += (_, _) => ChangedFields(false);
        address.TextChanged += (_, _) => ChangedFields(true);
        port.TextChanged += (_, _) => ChangedFields(true);
        kind.SelectionChanged += (_, _) => ChangedFields(true);
        record.UpdateRow = UpdateRow;
        card.Visibility = provisional ? Visibility.Collapsed : Visibility.Visible;
        proxies.Add(record); proxyList.Children.Add(card); UpdateRow(); UpdateTestButton(record);
        if (!provisional) { RefreshChoices(); Changed(); }
        return record;
    }
    DailyUpstream? SavedEndpoint(ProxyRow row)
    {
        var saved = state?.SavedConfiguration?.Upstreams.FirstOrDefault(p => p.Id == row.Id);
        if (state is null || state.State == ExperimentalRunState.Unavailable || state.SavedRevision <= 0 || saved is null || row.Kind.SelectedValue is not ExperimentalProxyKind kind || !int.TryParse(row.Port.Text, out int port) || saved.Kind != kind || saved.Ipv4 != row.Address.Text.Trim() || saved.Port != port) return null;
        return saved;
    }
    void UpdateTestButton(ProxyRow row)
    {
        bool eligible = SavedEndpoint(row) is not null && !uncertain && !busy && !row.Testing;
        row.TestButton.IsEnabled = eligible;
        if (!row.Testing && !row.HasResult) { row.TestStatus.Foreground = DailyChrome.Muted; row.TestStatus.Text = SavedEndpoint(row) is null ? "保存后可测试" : "尚未测试"; }
    }
    void InvalidateTest(ProxyRow row) { row.EndpointGeneration++; row.HasResult = false; ClearTestDetail(row); UpdateTestButton(row); }
    void InvalidateTests() { foreach (var row in proxies) InvalidateTest(row); }
    static void ClearTestDetail(ProxyRow row) { row.TestDetail.Visibility = Visibility.Collapsed; row.TestDetail.Text = ""; }
    static void ShowTestResult(ProxyRow row, string status, string detail, bool succeeded = false)
    {
        row.HasResult = true;
        row.TestStatus.Text = status;
        row.TestStatus.Foreground = succeeded ? DailyChrome.Success : DailyChrome.Danger;
        row.TestDetail.Text = detail;
        row.TestDetail.Visibility = Visibility.Visible;
    }
    static string TestReason(string? code) => code switch
    {
        "timeout" or "connect_timeout" or "probe_timeout" => "测试超时，请检查代理和网络。",
        "probe_connect_failed" => "无法连接代理或建立代理通道，请检查配置。",
        "probe_dns_failed" => "代理域名无法解析到 IPv4 地址，请检查域名和网络。",
        "probe_tls_failed" => "测试目标的安全连接失败。",
        "probe_response_failed" => "测试目标的响应无效。",
        "probe_io_failed" => "测试连接中断，请检查代理和网络。",
        "probe_unavailable" => "测试暂不可用，请稍后重试。",
        "connection_refused" or "connect_refused" => "代理拒绝连接，请检查地址和端口。",
        "authentication_required" => "代理要求认证，当前不支持认证。",
        "proxy_rejected" => "代理拒绝测试请求。",
        null => "服务未提供具体原因。",
        _ => "服务未提供可识别的原因，请检查代理和网络。"
    };
    async Task TestUpstream(ProxyRow row)
    {
        var endpoint = SavedEndpoint(row);
        if (endpoint is null || uncertain || busy || row.Testing) { UpdateTestButton(row); return; }
        long revision = state!.SavedRevision, token = row.EndpointGeneration;
        row.Testing = true; row.HasResult = false; row.TestButton.IsEnabled = false; row.TestStatus.Foreground = DailyChrome.Muted; row.TestStatus.Text = "正在测试…"; ClearTestDetail(row);
        try
        {
            var result = await client.Send<DailyTestUpstreamResult>(DailyRoutingProtocol.TestUpstream, new DailyTestUpstreamPayload(row.Id, revision));
            if (!proxies.Contains(row) || row.EndpointGeneration != token || state?.SavedRevision != revision) return;
            if (!DailyRoutingValidation.IsCurrentTestResult(result, SavedEndpoint(row), revision)) { ShowTestResult(row, "测试未确认", "响应与当前已保存代理不一致，请刷新后重试。"); return; }
            string outcome = result.Outcome switch { DailyTestOutcome.Succeeded => "测试通过", DailyTestOutcome.Failed => "测试失败", _ => "测试不可用" };
            bool succeeded = result.Outcome == DailyTestOutcome.Succeeded;
            string detail = succeeded ? "仅验证代理可用，应用是否走代理请在连接页核对。" : TestReason(result.ReasonCode);
            ShowTestResult(row, outcome, $"{result.TestedAt.ToLocalTime():g} · {detail}", succeeded);
        }
        catch (RoutingServiceException ex)
        {
            if (proxies.Contains(row) && row.EndpointGeneration == token && state?.SavedRevision == revision)
                ShowTestResult(row, "测试不可用", ex.Code is "invalid_request" or "unsupported_version" or "unavailable" ? "当前服务不支持或暂不可用，请更新或检查服务。" : "请检查服务和已保存配置。");
        }
        catch (Exception)
        {
            if (proxies.Contains(row) && row.EndpointGeneration == token && state?.SavedRevision == revision)
                ShowTestResult(row, "测试未确认", "服务不可用或响应无效，请重试。");
        }
        finally { row.Testing = false; if (proxies.Contains(row)) UpdateTestButton(row); }
    }
    RuleRow AddRule(DailyRule? source = null, bool provisional = false)
    {
        var path = Field(source?.Executable ?? "");
        var enabled = new Fluent.ToggleSwitch { IsChecked = source?.Enabled ?? true, MinHeight = 38,
            OnContent = string.Empty, OffContent = string.Empty };
        var action = new ComboBox
        {
            ItemsSource = new[] { new ActionOption(ExperimentalAction.Proxy, "代理"), new ActionOption(ExperimentalAction.Direct, "直连"), new ActionOption(ExperimentalAction.Block, "阻止") },
            DisplayMemberPath = "Name", SelectedValuePath = "Value", SelectedValue = source?.Action ?? ExperimentalAction.Direct
        };
        var proxy = new ComboBox { DisplayMemberPath = "Label", SelectedValuePath = "Id" };
        var id = source?.Id ?? Guid.NewGuid();
        string automation = "WinfluxV3Rule_" + id.ToString("N");
        AutomationProperties.SetAutomationId(path, automation + "_Path"); AutomationProperties.SetAutomationId(proxy, automation + "_Upstream");
        AutomationProperties.SetAutomationId(action, automation + "_Action"); AutomationProperties.SetAutomationId(enabled, automation + "_Enabled");
        AutomationProperties.SetName(path, "应用程序完整路径"); AutomationProperties.SetName(action, "规则动作"); AutomationProperties.SetName(proxy, "规则上游代理");

        var header = DailyChrome.Columns(RuleColumns);
        header.MinHeight = 50;
        var appIcon = new Border { Width = 32, Height = 32, Background = DailyChrome.Selection,
            CornerRadius = (CornerRadius)FindResource("ControlCornerRadius"), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var appName = DailyChrome.Cell(strong: true);
        var fileName = DailyChrome.Cell(); fileName.FontSize = 12; fileName.Foreground = DailyChrome.Muted;
        var names = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(appName); names.Children.Add(fileName);
        var app = new DockPanel { Margin = new Thickness(0, 0, 10, 0) };
        app.Children.Add(appIcon); app.Children.Add(names);
        var actionText = DailyChrome.Cell(); var actionDot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var actionBadge = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actionBadge.Children.Add(actionDot); actionBadge.Children.Add(actionText);
        var proxyText = DailyChrome.Cell(); proxyText.Margin = new Thickness(0, 0, 8, 0);
        RuleRow? record = null;
        var edit = EditButton(automation, () => OpenRuleEditor(record!, false));
        edit.HorizontalAlignment = HorizontalAlignment.Left;
        DailyChrome.Put(header, 0, app); DailyChrome.Put(header, 1, actionBadge); DailyChrome.Put(header, 2, proxyText);
        DailyChrome.Put(header, 3, enabled); DailyChrome.Put(header, 4, edit);

        var editor = new StackPanel(); var fileEdit = new DockPanel(); var browse = Button("浏览", () =>
        {
            var picker = new OpenFileDialog { Filter = "可执行文件 (*.exe)|*.exe", CheckFileExists = true };
            if (picker.ShowDialog(Window.GetWindow(this)) == true) SelectRuleFile(record!, picker.FileName);
        });
        browse.Margin = new Thickness(8, 0, 0, 0); DockPanel.SetDock(browse, Dock.Right); fileEdit.Children.Add(browse); fileEdit.Children.Add(path);
        var identity = DailyChrome.Cell(strong: true);
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = DailyChrome.Danger, Margin = new Thickness(0, 3, 0, 6), Visibility = Visibility.Collapsed };
        editor.Children.Add(Labeled("应用名称", identity)); editor.Children.Add(Labeled("可执行文件完整路径", fileEdit));
        editor.Children.Add(Labeled("动作", action));
        var proxyField = Labeled("代理", proxy); editor.Children.Add(proxyField);
        editor.Children.Add(hint);

        var card = DailyChrome.TableRow(header);
        record = new RuleRow(id, path, enabled, action, proxy, hint, card, editor, edit);
        string? inspected = null;
        void UpdateRow()
        {
            if (inspected != path.Text)
            {
                inspected = path.Text;
                var (label, file, image) = AppIdentity(path.Text);
                appName.Text = identity.Text = label;
                fileName.Text = file;
                app.ToolTip = path.Text;
                appIcon.Child = image is null ? DailyChrome.Glyph("\uECAA", DailyChrome.Blue) : new Image { Source = image, Width = 22, Height = 22 };
                AutomationProperties.SetName(edit, "编辑 " + label);
                AutomationProperties.SetName(enabled, "启用规则 " + label);
            }
            var selected = RuleAction(record);
            actionText.Text = selected switch { ExperimentalAction.Proxy => "代理", ExperimentalAction.Direct => "直连", _ => "阻止" };
            actionDot.Fill = selected switch { ExperimentalAction.Proxy => DailyChrome.Blue, ExperimentalAction.Direct => DailyChrome.Muted, _ => DailyChrome.Danger };
            proxyText.Text = selected == ExperimentalAction.Proxy ? (proxy.SelectedItem as Choice)?.Name ?? "—" : "—";
            proxyText.ToolTip = proxyText.Text;
        }
        void ActionChanged()
        {
            var usesProxy = RuleAction(record) == ExperimentalAction.Proxy;
            proxy.IsEnabled = usesProxy;
            proxyField.Visibility = usesProxy ? Visibility.Visible : Visibility.Collapsed;
            if (!usesProxy) proxy.SelectedIndex = -1;
        }
        void ChangedFields()
        {
            UpdateRuleHint(record);
            if (editingRow == card) return;
            UpdateRow(); Changed();
        }
        record.UpdateRow = UpdateRow;
        card.Visibility = provisional ? Visibility.Collapsed : Visibility.Visible;
        rules.Add(record); ruleList.Children.Add(card); RefreshChoices(); proxy.SelectedValue = source?.UpstreamId;
        ActionChanged(); UpdateRow(); UpdateRuleHint(record);
        path.TextChanged += (_, _) =>
        {
            if (!string.Equals(path.Text, record.PickedPath, StringComparison.OrdinalIgnoreCase)) record.PickedPath = null;
            if (editingRow == card) identity.Text = ApplicationTitle(Path.GetFileName(path.Text.Trim()));
            ChangedFields();
        };
        enabled.Checked += (_, _) => ChangedFields(); enabled.Unchecked += (_, _) => ChangedFields();
        proxy.SelectionChanged += (_, _) =>
        {
            if (proxy.SelectedValue is Guid && ReferenceEquals(invalidEditorField, proxy)) ResetEditorError();
            ChangedFields();
        };
        action.SelectionChanged += (_, _) => { ActionChanged(); ChangedFields(); };
        if (!provisional) Changed();
        return record;
    }
    static ExperimentalAction RuleAction(RuleRow row) => (ExperimentalAction)row.Action.SelectedValue;
    void SelectRuleFile(RuleRow row, string path) { row.Path.Text = path; row.PickedPath = path; UpdateRuleHint(row); }
    void UpdateRuleHint(RuleRow row)
    {
        if (row.Proxy.SelectedValue is Guid || RuleAction(row) != ExperimentalAction.Proxy)
        {
            AutomationProperties.SetHelpText(row.Proxy, "");
            row.Hint.Visibility = Visibility.Collapsed;
        }
        else if (AutomationProperties.GetHelpText(row.Proxy) is { Length: > 0 } pending)
        {
            row.Hint.Text = pending;
            return;
        }
        string value = row.Path.Text.Trim();
        if (string.IsNullOrWhiteSpace(value)) { row.Hint.Text = "请选择应用程序的 .exe 文件。"; return; }
        if (!Path.IsPathFullyQualified(value) || !value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) { row.Hint.Text = "请填写完整的 .exe 路径。"; return; }
        string selected = row.PickedPath is not null && string.Equals(value, row.PickedPath, StringComparison.OrdinalIgnoreCase) ? "已选择文件" : "已填写路径，请确认文件";
        row.Hint.Text = RuleAction(row) == ExperimentalAction.Proxy && row.Proxy.SelectedValue is not Guid ? selected + "；还需选择上游代理。" : selected + (state?.State == ExperimentalRunState.Running ? "；请核对动作后点击应用更改。" : "；完成后自动保存。");
    }
    bool IsReferenced(Guid id) => rules.Any(r => RuleAction(r) == ExperimentalAction.Proxy && r.Proxy.SelectedValue is Guid v && v == id);
    void RefreshChoices()
    {
        var names = proxies.Select(p => new Choice(p.Id, string.IsNullOrWhiteSpace(p.Name.Text) ? "未命名" : p.Name.Text.Trim())).ToArray();
        var duplicates = names.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = names.Select(item => item with { Duplicate = duplicates.Contains(item.Name) }).ToArray();
        bool prior = suppress; suppress = true;
        try { foreach (var row in rules) { object? selected = row.Proxy.SelectedValue; row.Proxy.ItemsSource = list; row.Proxy.SelectedValue = selected; if (editingRow != row.Element) row.UpdateRow(); } } finally { suppress = prior; }
    }
    void Move(RuleRow row, int delta) { int old = rules.IndexOf(row), next = old + delta; if (next < 0 || next >= rules.Count) return; rules.RemoveAt(old); rules.Insert(next, row); ruleList.Children.RemoveAt(old); ruleList.Children.Insert(next, row.Element); Changed(); }
    DailyConfiguration Draft()
    {
        var upstreams = new List<DailyUpstream>(); foreach (var p in proxies) { if (!int.TryParse(p.Port.Text, out int port) || port is < 1 or > 65535) throw new InvalidDataException("代理端口必须是 1–65535。"); upstreams.Add(new() { Id = p.Id, Name = p.Name.Text.Trim(), Kind = (ExperimentalProxyKind)p.Kind.SelectedValue, Ipv4 = p.Address.Text.Trim(), Port = port }); }
        var routeRules = rules.Select(r => new DailyRule { Id = r.Id, Executable = r.Path.Text.Trim(), Enabled = r.Enabled.IsChecked == true, Action = RuleAction(r), UpstreamId = RuleAction(r) == ExperimentalAction.Proxy && r.Proxy.SelectedValue is Guid id ? id : null }).ToArray();
        if (routeRules.Any(r => !Path.IsPathFullyQualified(r.Executable) || !r.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("请填写完整的 .exe 路径。");
        if (routeRules.Any(r => r.Action == ExperimentalAction.Proxy && r.UpstreamId is null)) throw new InvalidDataException("请选择上游代理。");
        bool[] a = checks.Children.Cast<CheckBox>().Select(c => c.IsChecked == true).ToArray(); var config = new DailyConfiguration { SchemaVersion = DailyRoutingProtocol.SchemaVersion, Upstreams = upstreams, Rules = routeRules, Acknowledge = new() { UnmatchedDirect = a[0], LoopbackExempt = a[1], MatchedNonTcpBlocked = a[2], ProxyIpv6Blocked = a[3], PrivateBypassNotImplemented = a[4] } };
        if (DailyRoutingValidation.Validate(config).Count != 0) throw new InvalidDataException("请检查代理名称、地址、端口、规则引用及五项确认。"); return config;
    }
    void SetFormError(string text)
    {
        proxyError.Text = ruleError.Text = text;
        proxyError.Visibility = ruleError.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    async Task ApplyDraft()
    {
        DailyConfiguration draft;
        SetFormError("");
        try { draft = Draft(); }
        catch (Exception ex)
        {
            SetFormError("请检查配置：" + ex.Message);
            if (ex is InvalidDataException && ex.Message == "请选择上游代理。" && rules.FirstOrDefault(r => RuleAction(r) == ExperimentalAction.Proxy && r.Proxy.SelectedValue is not Guid) is { } missing)
            {
                if (selectedSection != "应用规则") Navigate("应用规则");
                missing.Hint.Text = ex.Message;
                missing.Hint.Visibility = Visibility.Visible;
                OpenRuleEditor(missing, false, focusProxy: true);
                if (editingRow == missing.Element && editorError is { } error) EditorError(error, missing.Proxy, ex.Message);
            }
            return;
        }
        bool accepted = false;
        await Busy(async () =>
        {
            if (uncertain || pendingApply is not null || state is not { State: ExperimentalRunState.Running, RunId: { } run, ActiveSavedRevision: { } active, ActivePublicationId: { } publication } || state.ApplyPhase is DailyApplyPhase.Applying or DailyApplyPhase.Unknown) { UpdateStatus("请先刷新并确认运行和生效修订。"); return; }
            long revision = state.SavedRevision; submittedVersion = editVersion;
            var payload = new DailyApplyPayload { RunId = run, ExpectedSavedRevision = revision, ExpectedActiveSavedRevision = active, ExpectedPublicationId = publication, Configuration = draft };
            commitRun = run; commitRevision = null; commitReason = null; commitRechecked = false; commitState = CommitState.Submitting; uncertain = true; UpdateStatus("正在提交应用，等待服务回应。"); UpdateButtons();
            try
            {
                var receipt = await client.Send<DailyApplyAccepted>(DailyRoutingProtocol.Apply, payload);
                if (receipt.RunId != run || revision == long.MaxValue || receipt.SavedRevision != revision + 1) throw new InvalidDataException("应用受理身份不匹配。");
                pendingApply = receipt; commitState = CommitState.Accepted; uncertain = false; state = null; accepted = true;
                InvalidateTests(); testRevision = null; UpdateStatus("应用请求已受理，等待同一操作的服务确认；尚不能认定生效。");
            }
            catch (RoutingServiceException ex) when (ex.Code is "online_apply_unvalidated" or "invalid_request" or "unauthorized" or "unsupported_version" or "revision_conflict" or "request_id_conflict" or "run_conflict" or "unavailable")
            {
                uncertain = false; state = null; commitState = CommitState.Rejected; commitReason = ex.Code;
                UpdateStatus(ex.Code == "online_apply_unvalidated" ? "服务明确拒绝：当前环境的在线应用尚未验证开放；草稿已保留，请刷新状态。" : "服务明确拒绝应用（" + ex.Code + "）；草稿已保留，请刷新状态。");
            }
            catch { uncertainApplyRun = run; recoveryStopPending = false; state = null; commitState = CommitState.Unknown; UpdateStatus("应用结果未知，草稿已保留；请刷新核查，勿重复提交。"); }
        }, lockView: false);
        if (accepted && CanPoll) _ = AutoRefresh();
    }
    async Task Start()
    {
        bool accepted = false;
        await Busy(async () =>
        {
            if (!CanStart) { UpdateStatus("当前不能启动，请按启动旁的提示完成配置。"); return; }
            uncertain = true;
            var result = await client.Send<ExperimentalAccepted>(DailyRoutingProtocol.Start, new ExperimentalStartPayload
            {
                ExpectedSavedRevision = state!.SavedRevision,
                DurationSeconds = null
            });
            uncertain = false;
            state = null;
            accepted = true;
            UpdateStatus($"启动请求已接受：{result.RunId}，等待服务读回。");
        });
        if (accepted && CanPoll) _ = AutoRefresh();
    }
    Task Stop() => Busy(async () =>
    {
        bool recoveringApply = CanRecoverStop;
        if ((uncertain && !recoveringApply) || state?.RunId is not { } id ||
            state.State is ExperimentalRunState.Stopped or ExperimentalRunState.Idle or ExperimentalRunState.Unavailable)
            throw new InvalidOperationException("未取得可停止的运行标识，请先核查状态。");

        uncertain = true; if (recoveringApply) recoveryStopPending = true;
        ExperimentalAccepted result;
        try { result = await client.Send<ExperimentalAccepted>(DailyRoutingProtocol.Stop, new ExperimentalStopPayload { RunId = id }); }
        catch (RoutingServiceException ex) when (recoveringApply && ex.Code is ("invalid_request" or "revision_conflict" or "run_conflict" or "unauthorized" or "unsupported_version" or "unavailable")) { recoveryStopPending = false; state = null; UpdateStatus("停止请求被服务拒绝，应用结果仍未知；请刷新核查。"); return; }
        if (result.RunId != id) throw new InvalidDataException("停止响应的运行标识不匹配。");

        if (!recoveringApply) uncertain = false;
        state = null;
        UpdateStatus("停止请求已接受，等待服务确认。");
        var initial = await ReadRunState(id);
        if (initial is not null && initial.State is not (ExperimentalRunState.Unknown or ExperimentalRunState.Stopping))
        {
            Apply(initial);
            return;
        }

        if (initial is not null) Apply(initial, recheckingStop: true);
        await Task.Delay(StopRefreshDelay);
        var refreshed = await ReadRunState(id);
        if (refreshed is not null) Apply(refreshed);
        else if (initial is not null) Apply(initial);
        else UpdateStatus("停止请求已接受，暂未读到本次运行的状态，请刷新核查。");
    });

    async Task<DailyRoutingState?> ReadRunState(Guid runId)
    {
        if (SafeAvailability() is BrokerAvailability.Stopped or BrokerAvailability.NotInstalled) return null;
        try
        {
            var current = await client.Send<DailyRoutingState>(DailyRoutingProtocol.GetState, new DailyGetStatePayload());
            return current.RunId == runId ? current : null;
        }
        catch
        {
            return null;
        }
    }
    internal Task TestProxy(Guid id) => TestUpstream(proxies.Single(p => p.Id == id));
    internal string TestProxyText(Guid id) => proxies.Single(p => p.Id == id).TestStatus.Text;
    internal string TestProxyDetail(Guid id) => proxies.Single(p => p.Id == id).TestDetail is { Visibility: Visibility.Visible } detail ? detail.Text : "";
    internal void TestProxyAddress(Guid id, string address) => proxies.Single(p => p.Id == id).Address.Text = address;
    internal void TestProxyKind(Guid id, ExperimentalProxyKind kind) => proxies.Single(p => p.Id == id).Kind.SelectedValue = kind;
    internal void TestProxyPort(Guid id, string value) => proxies.Single(p => p.Id == id).Port.Text = value;
    internal bool TestProxyEnabled(Guid id) => proxies.Single(p => p.Id == id).TestButton.IsEnabled;
    internal Task TestSave() => Save();
    internal Task TestApply() => ApplyDraft();
    internal bool TestCanApply => applyProxy.IsEnabled;
    internal string TestCommitNotice => string.Concat(ruleNotice.Inlines.OfType<Run>().Select(run => run.Text));
    internal bool TestCommitVisible => ruleCommit.Visibility == Visibility.Visible;
    internal Task TestCheckCommit() => CheckCommit();
    internal Task TestStart() => Start();
    internal Task TestStop() => Stop();
    internal void TestRename(Guid id, string value) => proxies.Single(p => p.Id == id).Name.Text = value;
    internal void TestLoadDraft(DailyConfiguration config) { Load(config); Changed(); }
    internal DailyConfiguration TestDraft() => Draft();
    internal Task TestAutoRefresh() => AutoRefresh(false);
    internal string TestStatus => status.Text;
    internal bool TestDirty => dirty;
    internal bool TestPolling => timer.IsEnabled;
    internal TextBox? TestFirstRuleControl => rules.Count == 0 ? null : rules[0].Path;
    internal bool TestFirstRuleCollapsed => rules.Count > 0 && editingRow != rules[0].Element;
    internal bool TestCanSave => SaveReady;
    internal bool TestCanStart => start.IsEnabled;
    internal string TestStartText => (string)start.Content;
    internal bool TestCanStop => stop.IsEnabled;
    internal string TestStartHint => startHint.Text;
    internal string TestFailureDetails => failurePanel.Visibility == Visibility.Visible ? failureInfo.Text : "";
    internal bool TestHasFailureDetails => failureToggle.Visibility == Visibility.Visible;
    internal void TestToggleFailureDetails() => failureToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    internal bool TestStartHintVisible => startHint.Visibility == Visibility.Visible;
    internal string TestFormError => ruleError.Text;
    internal void TestAddProxy(DailyUpstream upstream) => AddProxy(upstream);
    internal void TestAddProxyFromUser() => AddProxyFromUser();
    internal TextBox TestLastProxyName => proxies[^1].Name;
    internal TextBox TestLastProxyAddress => proxies[^1].Address;
    internal TextBox TestLastProxyPort => proxies[^1].Port;
    internal ComboBox TestLastProxyKind => proxies[^1].Kind;
    internal CheckBox TestProxyLimit(int index) => (CheckBox)proxyChecks.Children[index];
    internal string[] TestLimitTexts => checks.Children.Cast<CheckBox>().Select(c => (string)c.Content).ToArray();
    internal ComboBox TestRuleProxy(Guid id) => rules.Single(r => r.Id == id).Proxy;
    internal void TestNavigateFlow(string section) => Navigate(section);
    internal void TestFilterConnections(string application) => connections.TestFilter(application, "");
    internal string TestSelectedSection => selectedSection;
    internal string TestFlowHint => flowHint.Text;
    internal bool TestCanViewConnections => state?.State == ExperimentalRunState.Running && !uncertain && pendingApply is null;
    internal void TestConfirmProxyLimits() { foreach (CheckBox check in proxyChecks.Children) check.IsChecked = true; }
    internal string TestRuleHint(Guid id) => rules.Single(r => r.Id == id).Hint.Text;
    internal void TestExpandRule(Guid id) => OpenRuleEditor(rules.Single(r => r.Id == id), false);
    internal void TestFinishEditor() => finishEditor?.Invoke();
    internal void TestCancelEditor() => cancelEditor?.Invoke();
    internal void TestPickRuleFile(Guid id, string path) => SelectRuleFile(rules.Single(r => r.Id == id), path);
    internal bool TestIsReferenced(Guid id) => IsReferenced(id);
    internal void TestSelectUpstream(Guid id, Guid proxyId) => rules.Single(r => r.Id == id).Proxy.SelectedValue = proxyId;
    internal void TestSetAction(Guid id, ExperimentalAction action) => rules.Single(r => r.Id == id).Action.SelectedValue = action;
    internal void TestRulePath(Guid id, string value) => rules.Single(r => r.Id == id).Path.Text = value;

}

