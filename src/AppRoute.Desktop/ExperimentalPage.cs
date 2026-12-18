using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;
using AppRoute.Contracts;
using Microsoft.Win32;

namespace AppRoute.Desktop;
internal sealed class ExperimentalPage : StackPanel, IRoutingPage, IRoutingTray
{
    readonly ExperimentalClient client;
    readonly DispatcherTimer pollTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    long generation; long? displayedRevision; bool autoInFlight, commandBusy; Window? hostWindow;
    readonly Func<BrokerAvailability> brokerStatus;
    readonly Button saveButton, ruleSaveButton, startButton, stopButton;
    readonly StackPanel runSection = new(), proxySection = new(), ruleSection = new();
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 15) };
    readonly ComboBox proxyKind = new() { ItemsSource = new[] { new KeyValuePair<string, ExperimentalProxyKind>("SOCKS5", ExperimentalProxyKind.Socks5), new KeyValuePair<string, ExperimentalProxyKind>("HTTP CONNECT", ExperimentalProxyKind.HttpConnect) }, DisplayMemberPath = "Key", SelectedValuePath = "Value", SelectedValue = ExperimentalProxyKind.Socks5, Margin = new Thickness(0, 3, 0, 10) };
    readonly TextBox ip = new() { Text = "127.0.0.1", Margin = new Thickness(0, 3, 0, 10) }, port = new() { Text = "1080", Margin = new Thickness(0, 3, 0, 10) }, duration = new() { Text = ExperimentalProtocol.DefaultDurationSeconds.ToString(), Margin = new Thickness(0, 3, 0, 10) };
    readonly CheckBox continuous = new() { Content = "持续运行（手动停止）", IsChecked = false, Margin = new Thickness(0, 4, 0, 8) };
    readonly StackPanel rules = new(), checks = new(); readonly List<(TextBox path, ComboBox action)> entries = new();
    ExperimentalState? state; bool dirty, suppress, uncertain, recoveryNeedsRefresh; string statusMessage = "";
    public ExperimentalPage() : this(new ExperimentalClient(new ExperimentalPipeTransport(new WindowsBrokerInspector()))) { }
    internal ExperimentalPage(ExperimentalClient client, Func<BrokerAvailability>? brokerStatus = null)
    {
        this.client = client; this.brokerStatus = brokerStatus ?? BrokerStatus.Query;
        AutomationProperties.SetAutomationId(status, "WinfluxRoutingStatus");
        AutomationProperties.SetAutomationId(ip, "WinfluxProxyIpv4");
        AutomationProperties.SetAutomationId(duration, "WinfluxDurationSeconds");
        pollTimer.Tick += async (_, _) => await AutoRefresh();
        IsVisibleChanged += (_, _) => UpdatePolling();
        Loaded += (_, _) => { hostWindow = Window.GetWindow(this); if (hostWindow is not null) hostWindow.StateChanged += HostStateChanged; UpdatePolling(); };
        Unloaded += (_, _) => { if (hostWindow is not null) hostWindow.StateChanged -= HostStateChanged; hostWindow = null; generation++; pollTimer.Stop(); };
        Children.Add(new TextBlock { Text = "IPv4 TCP · 无认证代理", FontSize = 15, Foreground = Brushes.DimGray, Margin = new Thickness(0, 0, 0, 10) }); Children.Add(status);
        Children.Add(Button("刷新状态", async () => await Refresh()));
        Children.Add(runSection); Children.Add(proxySection); Children.Add(ruleSection);
        AutomationProperties.SetAutomationId(runSection, "WinfluxPageStatus"); AutomationProperties.SetAutomationId(proxySection, "WinfluxPageProxy"); AutomationProperties.SetAutomationId(ruleSection, "WinfluxPageRules");
        var controls = new WrapPanel(); startButton = Button("启动", async () => await Start()); stopButton = Button("停止当前运行", async () => await Stop()); controls.Children.Add(startButton); controls.Children.Add(stopButton); runSection.Children.Add(controls);
        runSection.Children.Add(new TextBlock { Text = "关闭窗口不会停止运行；开始和停止被接受均不代表操作完成。状态未知时，启动使用已保存规则并先核查上一轮；停止先核查并结束上一轮。", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, Margin = new Thickness(0, 8, 0, 15) });
        AutomationProperties.SetName(continuous, "持续运行（手动停止）"); runSection.Children.Add(continuous);
        continuous.Checked += (_, _) => duration.IsEnabled = false; continuous.Unchecked += (_, _) => duration.IsEnabled = true;
        Label(runSection, "最长运行秒数（1–600）"); runSection.Children.Add(duration);
        proxySection.Children.Add(new TextBlock { Text = "当前支持一个上游；保存后供下次启动使用。", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray });
        Label(proxySection, "代理类型（无认证）"); proxySection.Children.Add(proxyKind); Label(proxySection, "代理 IPv4 地址"); proxySection.Children.Add(ip); Label(proxySection, "端口"); proxySection.Children.Add(port);
        var proxyActions = new WrapPanel(); proxyActions.Children.Add(Button("验证配置", ValidateConfiguration)); saveButton = Button("保存实验配置", async () => await Save()); proxyActions.Children.Add(saveButton); proxySection.Children.Add(proxyActions);
        ruleSection.Children.Add(new TextBlock { Text = "按顺序首次匹配；未匹配流量直连。保存后供下次启动使用。", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray });
        Label(ruleSection, "有序规则（首次匹配）"); ruleSection.Children.Add(rules); ruleSection.Children.Add(Button("添加可执行文件规则", AddRule));
        Label(ruleSection, "请逐项确认实验限制"); ruleSection.Children.Add(checks);
        foreach (string text in new[] { "未匹配流量 Direct", "回环流量豁免", "匹配的非 TCP 流量阻止", "Proxy 规则的 IPv6 流量阻止", "尚未实现私有网络绕过" }) { var cb = new CheckBox { Content = text, Margin = new Thickness(0, 5, 0, 5) }; cb.Checked += (_, _) => Changed(); cb.Unchecked += (_, _) => Changed(); checks.Children.Add(cb); }
        var ruleActions = new WrapPanel(); ruleActions.Children.Add(Button("验证配置", ValidateConfiguration)); ruleSaveButton = Button("保存实验配置", async () => await Save()); ruleActions.Children.Add(ruleSaveButton); ruleSection.Children.Add(ruleActions);
        proxyKind.SelectionChanged += (_, _) => Changed();
        ip.TextChanged += (_, _) => Changed(); port.TextChanged += (_, _) => Changed(); UpdateStatus("正在等待读取实验服务状态。"); UpdateButtons();
    }
    bool CanPoll => IsVisible && hostWindow is not null && hostWindow.WindowState != WindowState.Minimized;
    void HostStateChanged(object? sender, EventArgs e) => UpdatePolling();
    void UpdatePolling() { generation++; if (CanPoll) pollTimer.Start(); else pollTimer.Stop(); }
    static void Label(Panel panel, string text) => panel.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 12, 0, 3), FontWeight = FontWeights.SemiBold });
    public UIElement View => this;
    public event Action<TrayRoutingState>? TrayStateChanged;
    public TrayRoutingState GetTrayState()
    {
        if (commandBusy) return new("正在操作，等待确认", false, false);
        if (uncertain || recoveryNeedsRefresh) return new("结果待确认，请打开窗口核查", false, false);
        if (state is null || state.State == ExperimentalRunState.Unavailable) return new("服务不可用", false, false);
        bool unknown = state.State == ExperimentalRunState.Unknown;
        bool canStart = (unknown || state.State is ExperimentalRunState.Idle or ExperimentalRunState.Stopped) && (unknown || !dirty) && state.SavedRevision > 0 && state.SavedConfiguration is not null;
        bool canStop = unknown || (state.RunId is not null && state.State is ExperimentalRunState.Starting or ExperimentalRunState.Running or ExperimentalRunState.Stopping);
        string text = StateLabel(state.State);
        if (state.State == ExperimentalRunState.Running && state.ObservedNativeRevision is > 0 && state.AppliedSavedRevision is { } rev) text += $" · 已生效修订 {rev}";
        if (dirty) text += " · 有未保存编辑";
        return new(text, canStart, canStop);
    }
    public Task TrayRefresh() => Refresh(); public Task TrayStart() => Start(); public Task TrayStop() => Stop();
    public void ConfigureDaily() { continuous.IsChecked = true; SelectSection("运行状态"); }
    public void SelectSection(string section)
    {
        bool all = section == "实验性IPv4 TCP";
        if (section is "连接" or "设置") { UpdateStatus("当前 v2 服务不提供此页面的 v3 数据；请检查服务版本。" ); }
        runSection.Visibility = all || section == "运行状态" ? Visibility.Visible : Visibility.Collapsed;
        proxySection.Visibility = all || section == "代理服务器" ? Visibility.Visible : Visibility.Collapsed;
        ruleSection.Visibility = all || section == "应用规则" ? Visibility.Visible : Visibility.Collapsed;
    }
    void ValidateConfiguration() { try { Configuration(); UpdateStatus("配置字段有效；尚未保存或生效。"); } catch (Exception ex) { UpdateStatus("请检查配置：" + ex.Message); } }
    static Button Button(string text, Action action) { var b = new Button { Content = text, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 8) }; b.Click += (_, _) => action(); return b; }
    void Changed() { if (!suppress) { dirty = true; UpdateStatus(statusMessage); NotifyTray(); } }
    void AddRule() => AddRule("", ExperimentalAction.Direct);
    void AddRule(string pathValue, ExperimentalAction selected)
    {
        var line = new DockPanel { Margin = new Thickness(0, 3, 0, 3) }; var path = new TextBox { Text = pathValue, MinWidth = 200, Margin = new Thickness(0, 0, 8, 0) }; var action = new ComboBox { ItemsSource = Enum.GetValues<ExperimentalAction>(), SelectedItem = selected, Width = 90, Margin = new Thickness(0, 0, 8, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal }; buttons.Children.Add(Button("浏览", () => { var f = new OpenFileDialog { Filter = "可执行文件 (*.exe)|*.exe", CheckFileExists = true }; if (f.ShowDialog() == true) path.Text = f.FileName; })); buttons.Children.Add(Button("上移", () => Move(line, -1))); buttons.Children.Add(Button("下移", () => Move(line, 1))); buttons.Children.Add(Button("删除", () => { int i = rules.Children.IndexOf(line); if (i >= 0) { rules.Children.RemoveAt(i); entries.RemoveAt(i); Changed(); } })); DockPanel.SetDock(buttons, Dock.Right); DockPanel.SetDock(action, Dock.Right); line.Children.Add(buttons); line.Children.Add(action); line.Children.Add(path); rules.Children.Add(line); entries.Add((path, action)); path.TextChanged += (_, _) => Changed(); action.SelectionChanged += (_, _) => Changed(); Changed();
    }
    void Move(UIElement line, int offset) { int from = rules.Children.IndexOf(line), to = from + offset; if (to < 0 || to >= entries.Count) return; var entry = entries[from]; entries.RemoveAt(from); entries.Insert(to, entry); rules.Children.RemoveAt(from); rules.Children.Insert(to, line); Changed(); }
    void UpdateStatus(string text) { statusMessage = text; status.Text = text + (dirty ? " · 有未保存编辑" : ""); }
    void NotifyTray() => TrayStateChanged?.Invoke(GetTrayState());
    void UpdateButtons()
    {
        bool available = !uncertain && !recoveryNeedsRefresh && state is not null && state.State != ExperimentalRunState.Unavailable;
        bool unknown = state?.State == ExperimentalRunState.Unknown;
        saveButton.IsEnabled = available && !unknown; ruleSaveButton.IsEnabled = saveButton.IsEnabled;
        startButton.IsEnabled = available && (!unknown || (state!.SavedRevision > 0 && state.SavedConfiguration is not null));
        stopButton.IsEnabled = available;
        NotifyTray();
    }
    static string OfflineMessage(BrokerAvailability availability) => availability switch { BrokerAvailability.NotInstalled => "实验服务未安装，请先按安装说明完成安装。", BrokerAvailability.Stopped => "实验服务已停止，请按使用说明启动服务。", _ => "实验服务暂不可用，请检查服务及安装状态后重试。" };
    static string StateLabel(ExperimentalRunState value) => value switch
    {
        ExperimentalRunState.Unavailable => "不可用", ExperimentalRunState.Idle => "空闲", ExperimentalRunState.Starting => "启动中",
        ExperimentalRunState.Running => "运行中", ExperimentalRunState.Stopping => "停止中", ExperimentalRunState.Stopped => "已停止",
        ExperimentalRunState.Faulted => "故障", _ => "未知"
    };
    BrokerAvailability SafeBrokerStatus() { try { return brokerStatus(); } catch { return BrokerAvailability.Other; } }
    async Task Busy(Func<Task> work)
    {
        if (commandBusy) return; commandBusy = true; generation++; NotifyTray(); IsEnabled = false;
        try { await work(); }
        catch (Exception ex) { UpdateStatus("不可用或结果未知：" + ex.Message + (recoveryNeedsRefresh ? " · 请刷新状态后再操作。" : "")); }
        finally { commandBusy = false; IsEnabled = true; UpdateButtons(); }
    }
    public async Task Refresh() => await Busy(async () =>
    {
        state = null; UpdateButtons(); var availability = SafeBrokerStatus();
        if (availability is BrokerAvailability.NotInstalled or BrokerAvailability.Stopped) { displayedRevision = null; UpdateStatus(OfflineMessage(availability)); return; }
        try { var value = await client.Send<ExperimentalState>(ExperimentalProtocol.GetState, new ExperimentalGetStatePayload()); recoveryNeedsRefresh = false; ApplyState(value); }
        catch { displayedRevision = null; UpdateStatus(OfflineMessage(SafeBrokerStatus())); }
    });
    async Task AutoRefresh(bool requireVisible = true)
    {
        if (autoInFlight || commandBusy || (requireVisible && !CanPoll)) return;
        autoInFlight = true; long observedGeneration = generation;
        try
        {
            var availability = SafeBrokerStatus();
            ExperimentalState? value = null;
            if (availability is not (BrokerAvailability.NotInstalled or BrokerAvailability.Stopped)) value = await client.Send<ExperimentalState>(ExperimentalProtocol.GetState, new ExperimentalGetStatePayload());
            if (observedGeneration != generation || commandBusy || (requireVisible && !CanPoll)) return;
            if (value is null) { state = null; displayedRevision = null; UpdateStatus(OfflineMessage(availability)); UpdateButtons(); return; }
            ApplyState(value); // Automatic reads never clear the manual refresh gate after a failed mutation.
        }
        catch
        {
            if (observedGeneration != generation || commandBusy || (requireVisible && !CanPoll)) return;
            state = null; displayedRevision = null; UpdateStatus(OfflineMessage(SafeBrokerStatus())); UpdateButtons();
        }
        finally { autoInFlight = false; }
    }
    void ApplyState(ExperimentalState s)
    {
        state = s;
        bool showSaved = !dirty && !uncertain && s.State != ExperimentalRunState.Unavailable && s.SavedConfiguration is not null;
        if (s.State == ExperimentalRunState.Unavailable || s.SavedConfiguration is null) displayedRevision = null;
        if (showSaved && displayedRevision != s.SavedRevision) { Load(s.SavedConfiguration); displayedRevision = s.SavedRevision; }
        var message = $"{StateLabel(s.State)} · 已保存修订 {s.SavedRevision}";
        if (s.State == ExperimentalRunState.Running && s.ObservedNativeRevision is > 0 && s.AppliedSavedRevision is { } applied)
        {
            message += $" · 规则修订 {applied} 已生效";
            if (s.SavedRevision > applied) message += " · 新保存的规则将在下次启动时使用";
        }
        if (s.RunId is { } run) message += $" · 运行 {run}";
        string phase = PhaseLabel(s.ReasonCode); if (phase.Length > 0) message += " · " + phase;
        if (!string.IsNullOrWhiteSpace(s.ReasonCode)) message += $"（诊断：{s.ReasonCode}）";
        if (s.State == ExperimentalRunState.Unavailable) message += " · 请检查服务和驱动状态。";
        if (s.State == ExperimentalRunState.Unknown && showSaved) message += " · 显示的是已保存配置，实际运行状态仍未知。";
        if (s.State == ExperimentalRunState.Unknown) message += " · 启动使用已保存规则并先核查上一轮；停止将核查并结束上一轮。";
        if (uncertain) message += " · 上次保存结果未知，请先核查。";
        if (recoveryNeedsRefresh) message += " · 请手动刷新状态后再操作。";
        UpdateStatus(message); UpdateButtons();
    }
    internal static string PhaseLabel(string? code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        if (code == "recovery_verified_stopped") return "已核查并停止";
        if (code == "recovery_verified_starting") return "正在启动新一轮";
        foreach (var (prefix, verb) in new[] { ("driver_load", "加载驱动"), ("driver_unload", "卸载驱动"), ("worker_launch", "启动工作进程"), ("worker_authorize", "授权工作进程"), ("worker_observation", "等待策略确认") })
        {
            if (!code.StartsWith(prefix + "_", StringComparison.Ordinal)) continue;
            return code[(prefix.Length + 1)..] switch { "failed" => verb + "失败", "slow" => verb + "耗时较长", "completed" => verb + "已完成", "pending" => "正在" + verb, _ => verb + "状态待确认" };
        }
        if (code.StartsWith("recovery_", StringComparison.Ordinal) && (code.Contains("unconfirmed", StringComparison.Ordinal) || code.Contains("unproven", StringComparison.Ordinal) || code.Contains("not_stopped", StringComparison.Ordinal))) return "恢复核查未完成，请检查诊断";
        if (code.Contains("failed", StringComparison.Ordinal) || code.Contains("failure", StringComparison.Ordinal) || code.Contains("unconfirmed", StringComparison.Ordinal) || code.Contains("unknown", StringComparison.Ordinal)) return "操作未确认，请检查诊断并刷新";
        if (code.StartsWith("recovery_", StringComparison.Ordinal) || code is "restart_requires_reconciliation" or "existing_objects_unknown") return "正在核查上一轮运行";
        return code switch { "preparing" => "正在准备启动", "stop_requested" => "正在停止", "experimental_store_incompatible" => "配置格式不兼容", _ => "" };
    }
    void Load(ExperimentalConfiguration? config) { if (config is null) return; suppress = true; try { proxyKind.SelectedValue = config.Proxy.Kind; ip.Text = config.Proxy.Ipv4; port.Text = config.Proxy.Port.ToString(); rules.Children.Clear(); entries.Clear(); foreach (var r in config.Rules) AddRule(r.Executable, r.Action); foreach (CheckBox cb in checks.Children) cb.IsChecked = true; } finally { suppress = false; } }
    ExperimentalConfiguration Configuration()
    {
        if (!int.TryParse(port.Text, out var p)) throw new InvalidOperationException("端口必须是数字。");
        var a = checks.Children.Cast<CheckBox>().Select(c => c.IsChecked == true).ToArray();
        var config = new ExperimentalConfiguration { SchemaVersion = ExperimentalProtocol.SchemaVersion, Proxy = new() { Kind = (ExperimentalProxyKind)proxyKind.SelectedValue, Ipv4 = ip.Text.Trim(), Port = p }, Rules = entries.Select(e => new ExperimentalRule { Executable = e.path.Text.Trim(), Action = (ExperimentalAction)e.action.SelectedItem }).ToArray(), Acknowledge = new() { UnmatchedDirect = a[0], LoopbackExempt = a[1], MatchedNonTcpBlocked = a[2], ProxyIpv6Blocked = a[3], PrivateBypassNotImplemented = a[4] } };
        if (config.Rules.Any(r => !Path.IsPathFullyQualified(r.Executable) || !r.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) || ExperimentalValidation.ValidateConfiguration(config).Count != 0) throw new InvalidOperationException("请检查 IPv4、端口、1–32 条完整 exe 路径及五项确认。"); return config;
    }
    void RequireAvailable() { if (uncertain || recoveryNeedsRefresh || state is null || state.State == ExperimentalRunState.Unavailable) throw new InvalidOperationException("服务不可用或操作结果待核查，请刷新状态后重试。"); }
    void RequireKnown() { RequireAvailable(); if (state!.State == ExperimentalRunState.Unknown) throw new InvalidOperationException("状态未知时不能保存，请先核查运行状态。"); }
    internal async Task Save() => await Busy(async () => { RequireKnown(); var snapshot = Configuration(); uncertain = true; var result = await client.Send<ExperimentalSaveResult>(ExperimentalProtocol.Save, new ExperimentalSavePayload { ExpectedSavedRevision = state!.SavedRevision, Configuration = snapshot }); if (state.SavedRevision == long.MaxValue || result.SavedRevision != state.SavedRevision + 1) throw new InvalidDataException("保存响应修订不连续。"); uncertain = false; state = state with { SavedRevision = result.SavedRevision, SavedConfiguration = snapshot }; dirty = false; ApplyState(state); });
    internal async Task Start()
    {
        bool acceptedRequest = false;
        await Busy(async () =>
    {
        RequireAvailable(); bool unknown = state!.State == ExperimentalRunState.Unknown;
        if ((!unknown && dirty) || state.SavedRevision <= 0 || state.SavedConfiguration is null || state.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped or ExperimentalRunState.Unknown)) throw new InvalidOperationException("请先确认已保存配置和服务状态。");
        int? d = null;
        if (continuous.IsChecked != true)
        {
            if (!int.TryParse(duration.Text, out int seconds) || !ExperimentalProtocol.IsValidDurationSeconds(seconds)) throw new InvalidOperationException("运行时间须为 1–600 秒。");
            d = seconds;
        }
        recoveryNeedsRefresh = true;
        var accepted = await client.Send<ExperimentalAccepted>(ExperimentalProtocol.Start, new ExperimentalStartPayload { ExpectedSavedRevision = state.SavedRevision, DurationSeconds = d });
        recoveryNeedsRefresh = false; state = null; acceptedRequest = true; UpdateStatus($"启动请求已接受：{accepted.RunId}。{(unknown ? "服务将先核查上一轮；" : "")}正在等待状态更新。");
    });
        if (acceptedRequest && CanPoll) _ = AutoRefresh();
    }
    internal async Task Stop()
    {
        bool acceptedRequest = false;
        await Busy(async () =>
    {
        RequireAvailable(); bool unknown = state!.State == ExperimentalRunState.Unknown;
        if (!unknown && (state.RunId is null || state.State is not (ExperimentalRunState.Starting or ExperimentalRunState.Running or ExperimentalRunState.Stopping))) throw new InvalidOperationException("没有可停止的已知当前运行。");
        Guid? id = state.RunId; recoveryNeedsRefresh = true;
        var accepted = await client.Send<ExperimentalAccepted>(ExperimentalProtocol.Stop, new ExperimentalStopPayload { RunId = id });
        if (id is not null && accepted.RunId != id) throw new InvalidDataException("停止响应的运行标识不匹配。");
        recoveryNeedsRefresh = false; state = null; acceptedRequest = true; UpdateStatus("停止请求已接受；服务正在核查，尚不能认定已停止。");
    });
        if (acceptedRequest && CanPoll) _ = AutoRefresh();
    }
    internal void TestEdit(string address, string portValue, bool[] confirmations)
    {
        ip.Text = address; port.Text = portValue;
        if (entries.Count == 0) AddRule(@"C:\QA\fixture.exe", ExperimentalAction.Direct);
        for (int i = 0; i < 5; i++) ((CheckBox)checks.Children[i]).IsChecked = confirmations[i];
    }
    internal ExperimentalProxyKind TestKind { get => (ExperimentalProxyKind)proxyKind.SelectedValue; set => proxyKind.SelectedValue = value; }
    internal string TestAddress => ip.Text;
    internal string TestPort => port.Text;
    internal bool TestContinuous { get => continuous.IsChecked == true; set => continuous.IsChecked = value; }
    internal string TestDuration { get => duration.Text; set => duration.Text = value; }
    internal bool TestDurationEnabled => duration.IsEnabled;
    internal string TestContinuousName => AutomationProperties.GetName(continuous);
    internal TextBox? TestFirstRuleControl => entries.Count == 0 ? null : entries[0].path;
    internal (string Path, ExperimentalAction Action)[] TestRules => entries.Select(e => (e.path.Text, (ExperimentalAction)e.action.SelectedItem)).ToArray();
    internal Task TestAutoRefresh() => AutoRefresh(false);
    internal bool TestPolling => pollTimer.IsEnabled;
    internal string TestStatus => status.Text;
    internal string[] TestAutomationIds => [AutomationProperties.GetAutomationId(status), AutomationProperties.GetAutomationId(ip), AutomationProperties.GetAutomationId(duration)];
    internal (Visibility Run, Visibility Proxy, Visibility Rules) TestSections => (runSection.Visibility, proxySection.Visibility, ruleSection.Visibility);
    internal bool TestSaveEnabled => saveButton.IsEnabled;
    internal bool TestStartEnabled => startButton.IsEnabled;
    internal bool TestStopEnabled => stopButton.IsEnabled;
    internal bool TestMutationsEnabled => saveButton.IsEnabled || startButton.IsEnabled || stopButton.IsEnabled;

}



