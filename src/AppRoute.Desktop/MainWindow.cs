using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using AppRoute.Contracts;
using Proxy = AppRoute.Contracts.Proxy;

namespace AppRoute.Desktop;

internal sealed class MainWindow : Window
{
    const double DailyMinimumWidth = 900, DailyMinimumHeight = 600;
    readonly PipeClient client = new();
    readonly ExperimentalPage experiment;
    readonly IRoutingPage dailyPage;
    readonly Dictionary<string, Button> navButtons = new();
    readonly StackPanel nav = new(); readonly StackPanel body = new(); readonly TextBlock status = new();
    readonly Grid windowSurface = new(), windowShell = new();
    Profile draft = new() { Id = Guid.NewGuid(), Name = "默认配置" };
    WorkspaceState? state; bool dirty; string page = "仪表盘"; readonly bool preview; readonly bool dailyMode;
    readonly TextBlock dailyTitle = new() { FontSize = 28, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly Grid dailyHeading = new() { MinHeight = 46, Margin = new Thickness(0, 0, 0, 18) };
    static readonly Brush Blue = Brush("#2878F0"), Muted = Brush("#737B89"), Ink = Brush("#202632");
    static Brush Brush(string color) => (Brush)new BrushConverter().ConvertFromString(color)!;
    public MainWindow(bool preview, bool developmentPreview = false, ExperimentalPage? experimentalPage = null, IRoutingPage? dailyOverride = null)
    {
        experiment = experimentalPage ?? new ExperimentalPage();
        bool daily = !preview && !developmentPreview;
        if (daily) Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/AppRoute.Desktop;component/DailyStyles.xaml", UriKind.Relative) });
        dailyMode = daily; page = daily ? "运行状态" : "仪表盘";
        dailyPage = dailyOverride ?? (experimentalPage is not null ? experiment : new RoutingSession());
        if (daily) dailyPage.ConfigureDaily();
        this.preview = preview; Title = "Winflux"; Icon = BrandIcon.CreateWindowIcon(); Width = 1200; Height = 780; MinWidth = DailyMinimumWidth; MinHeight = DailyMinimumHeight; Background = Brush(daily ? "#FFFFFF" : "#F6F7F9"); FontFamily = new FontFamily("Microsoft YaHei UI"); if (daily) FontSize = 14;
        windowShell.ColumnDefinitions.Add(new() { Width = new GridLength(daily ? 179 : 210) }); windowShell.ColumnDefinitions.Add(new());
        windowSurface.Background = Background; windowSurface.UseLayoutRounding = daily; windowSurface.Children.Add(windowShell); Content = windowSurface;
        var side = new Border { Background = Brush(daily ? "#F4F5F7" : "#EDEFF2"), BorderBrush = DailyChrome.Line, BorderThickness = new Thickness(0, 0, daily ? 1 : 0, 0), Padding = new Thickness(17, 24, 17, 20), Child = nav }; windowShell.Children.Add(side);
        if (daily)
        {
            var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 3, 0, 26) };
            brand.Children.Add(new Image { Source = Icon, Width = 28, Height = 28, Margin = new Thickness(0, 0, 10, 0) });
            brand.Children.Add(new TextBlock { Text = "Winflux", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center });
            nav.Children.Add(brand);
            AddNav("运行状态"); AddNav("代理服务器"); AddNav("应用规则"); AddNav("连接");
            nav.Children.Add(new Border { Height = 1, Background = DailyChrome.Line, Margin = new Thickness(7, 8, 7, 9) });
            AddNav("设置");
            dailyHeading.ColumnDefinitions.Add(new()); dailyHeading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            dailyHeading.Children.Add(dailyTitle);
            if (dailyPage.HeaderActions is { } commands) DailyChrome.Put(dailyHeading, 1, commands);
        }
        else nav.Children.Add(new TextBlock { Text = "▣  Winflux", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Ink, Margin = new Thickness(5, 3, 0, 34) });
        if (!daily) { AddNav("仪表盘"); AddNav("实验性IPv4 TCP"); Caption("配置"); AddNav("代理"); AddNav("规则"); AddNav("配置"); Caption("自动化"); AddNav("自动化"); Caption("监控"); AddNav("连接"); AddNav("活动"); AddNav("设置"); }
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body }; Grid.SetColumn(scroll, 1); windowShell.Children.Add(scroll); body.Margin = daily ? new Thickness(23, 30, 23, 30) : new Thickness(30, 24, 30, 30);
        Render(); if (!preview) Loaded += async (_, _) => await StartInitialAsync(developmentPreview);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (!dailyMode) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (HwndSource.FromHwnd(handle)?.CompositionTarget is not { } target) return;

        var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var workArea = Rect.Transform(new Rect(area.X, area.Y, area.Width, area.Height), target.TransformFromDevice);
        FitDailyWindowToWorkArea(workArea);
    }

    internal void FitDailyWindowToWorkArea(Rect workArea)
    {
        var availableWidth = Math.Floor(workArea.Width);
        var availableHeight = Math.Floor(workArea.Height);
        if (availableWidth <= 0 || availableHeight <= 0) return;

        MinWidth = Math.Min(DailyMinimumWidth, availableWidth);
        MinHeight = Math.Min(DailyMinimumHeight, availableHeight);
        Width = Math.Clamp(Width, MinWidth, availableWidth);
        Height = Math.Clamp(Height, MinHeight, availableHeight);
        if (!double.IsNaN(Left)) Left = Math.Clamp(Left, workArea.Left, workArea.Right - Width);
        if (!double.IsNaN(Top)) Top = Math.Clamp(Top, workArea.Top, workArea.Bottom - Height);
    }

    internal Task StartInitialAsync(bool developmentPreview) => developmentPreview ? RunBusy(() => Refresh(false)) : dailyPage.Refresh();
    internal IRoutingTray? TrayRouting => dailyMode ? dailyPage as IRoutingTray : null;
    internal string TestCurrentPage => page;
    internal string[] TestNavAutomationIds => navButtons.Values.Select(System.Windows.Automation.AutomationProperties.GetAutomationId).ToArray();
    void Caption(string text) => nav.Children.Add(new TextBlock { Text = text, Foreground = Brush("#9BA1AA"), FontSize = 12, Margin = new Thickness(8, 18, 0, 6) });
    void AddNav(string name)
    {
        void OpenPage() { page = name; Render(); }
        var b = dailyMode
            ? DailyChrome.Button(name, OpenPage, Wpf.Ui.Controls.ControlAppearance.Transparent)
            : Button("  " + name, OpenPage, false);
        b.HorizontalContentAlignment = HorizontalAlignment.Left;
        if (dailyMode)
        {
            b.BorderThickness = new Thickness(0);
            var (label, glyph, id) = name switch
            {
                "运行状态" => ("概览", "\uE80F", "WinfluxNavStatus"), "代理服务器" => ("代理", "\uE950", "WinfluxNavProxy"),
                "应用规则" => (name, "\uE8FD", "WinfluxNavRules"), "连接" => (name, "\uE8AB", "WinfluxNavConnections"), _ => (name, "\uE713", "WinfluxNavSettings")
            };
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = DailyChrome.Glyph(glyph); icon.Width = 22; icon.Margin = new Thickness(0, 0, 9, 0);
            line.Children.Add(icon); line.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            b.Content = line; b.MinHeight = 42; b.Padding = new Thickness(11, 6, 10, 6);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            System.Windows.Automation.AutomationProperties.SetName(b, name);
            System.Windows.Automation.AutomationProperties.SetAutomationId(b, id);
        }
        b.Margin = new Thickness(0, 2, 0, 2); nav.Children.Add(b); navButtons[name] = b;
    }

    internal void SetDailyEditor(FrameworkElement editor, bool visible)
    {
        if (visible) windowSurface.Children.Add(editor); else windowSurface.Children.Remove(editor);
        windowShell.IsEnabled = !visible;
    }
    static Button Button(string text, Action action, bool primary = false)
    {
        var b = new Button { Content = text, Padding = new Thickness(14, 7, 14, 7), Background = primary ? Blue : Brushes.White, Foreground = primary ? Brushes.White : Ink, BorderBrush = primary ? Blue : Brush("#DCE1E8"), BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand, Margin = new Thickness(0, 0, 8, 0) }; b.Click += (_, _) => action(); return b;
    }
    static TextBlock Text(string text, double size = 14, Brush? color = null) => new() { Text = text, FontSize = size, Foreground = color ?? Ink, TextWrapping = TextWrapping.Wrap };
    static Border Card(UIElement child, string color = "#FFFFFF") => new() { Background = Brush(color), CornerRadius = new CornerRadius(10), Padding = new Thickness(20), Margin = new Thickness(0, 0, 14, 14), Child = child };
    void Render()
    {
        foreach (var (name, button) in navButtons) { bool selected = name == page; button.Background = selected ? DailyChrome.Selection : Brushes.Transparent; button.BorderBrush = Brushes.Transparent; button.Foreground = selected ? DailyChrome.Blue : DailyChrome.Ink; button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal; }
        if (dailyMode)
        {
            if (!body.Children.Contains(dailyPage.View)) { body.Children.Clear(); body.Children.Add(dailyHeading); body.Children.Add(dailyPage.View); }
            dailyTitle.Text = page == "运行状态" ? "概览" : page == "代理服务器" ? "代理" : page; dailyPage.SelectSection(page); return;
        }
        body.Children.Clear(); var title = Text(page, 25); title.FontWeight = FontWeights.SemiBold; title.Margin = new Thickness(0, 0, 0, 22); body.Children.Add(title);
        status.Text = state is null ? "服务离线 · 当前更改仅在本窗口中" : $"服务在线 · 已保存修订 {state.SavedRevision} · 活动修订 {state.Engine.ActiveRevision}";
        status.Foreground = Muted; status.Margin = new Thickness(0, 0, 0, 18);
        if (page is not ("实验性IPv4 TCP" or "应用代理")) body.Children.Add(status);
        switch (page) { case "仪表盘": Dashboard(); break; case "实验性IPv4 TCP": case "应用代理": body.Children.Add(experiment); break; case "代理": Proxies(); break; case "规则": Rules(); break; case "配置": Configuration(); break; default: body.Children.Add(Card(Text("此功能尚未开放。", 16, Muted))); break; }
    }
    internal void NavigateDaily(string target) { page = target; Render(); }
    internal void TestNavigate(string target) => NavigateDaily(target);
    internal bool TestStandardStatusVisible => body.Children.Contains(status);
    void Dashboard()
    {
        var panel = new StackPanel(); string backend = state is null ? "服务离线" : state.Engine.Backend switch { BackendState.Unavailable => "驱动不可用", BackendState.Active => "引擎运行中", BackendState.Simulated => "模拟后端", _ => "引擎状态：" + state.Engine.Backend };
        panel.Children.Add(Text(backend, 20)); panel.Children.Add(Text(state is null ? "无法读取实际引擎状态；请启动服务后刷新。" : $"网络锁：{LockText()} · 活动修订 {state.Engine.ActiveRevision} · {state.Engine.ReasonCode ?? "无附加说明"}", 13, Muted));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) }; actions.Children.Add(Button("刷新状态", async () => await RunBusy(() => Refresh(true)))); actions.Children.Add(Button("启动引擎", async () => await RunBusy(() => Engine(ServiceOperations.StartEngine)), true)); actions.Children.Add(Button("停止引擎", async () => await RunBusy(() => Engine(ServiceOperations.StopEngine)))); panel.Children.Add(actions); body.Children.Add(Card(panel, "#EAF1FA"));
        var cards = new UniformGrid { Columns = 3 }; cards.Children.Add(Summary("配置草稿", draft.Name, "保存不会自动生效", "#EAF1FB")); cards.Children.Add(Summary("代理", draft.Proxies.Count.ToString(), "当前草稿", "#F1ECFA")); cards.Children.Add(Summary("规则", draft.Rules.Count.ToString(), "按顺序首次匹配", "#F9F1E9")); body.Children.Add(cards);
        body.Children.Add(Card(Text("网络锁状态以服务报告为准；驱动不可用时网络锁未生效。", 14, Muted)));
    }
    string LockText() => state?.Engine.NetworkLock switch { LockState.Unavailable => "未生效（不可用）", LockState.Disabled => "未启用", LockState.Pending => "等待中", LockState.Armed => "已部署（尚需独立验证）", LockState.Degraded => "降级", _ => "未知" };
    static Border Summary(string label, string value, string detail, string color) { var p = new StackPanel(); p.Children.Add(Text(label, 14, Muted)); var v = Text(value, 24); v.Margin = new Thickness(0, 16, 0, 10); p.Children.Add(v); p.Children.Add(Text(detail, 12, Muted)); return Card(p, color); }
    void Proxies()
    {
        Toolbar("添加代理", () => EditProxy(null));
        if (draft.Proxies.Count == 0) { Empty("还没有代理", "添加 SOCKS5、HTTP CONNECT 或 HTTPS CONNECT 代理。认证凭据设置尚未开放。"); return; }
        TableHeader("名称", "类型", "服务器", "操作");
        foreach (var p in draft.Proxies)
        {
            var row = TableRow(); Cell(row, 0, p.Name); Cell(row, 1, p.Kind.ToString()); Cell(row, 2, $"{p.Host}:{p.Port}");
            Actions(row, () => EditProxy(p), () => DeleteProxy(p)); body.Children.Add(Card(row));
        }
    }
    void Rules()
    {
        Toolbar("添加规则", () => EditRule(null));
        if (draft.Rules.Count == 0) { Empty("还没有规则", "添加应用程序规则；未匹配的流量按 Direct 处理。"); return; }
        TableHeader("应用程序", "动作", "代理 / 网络锁", "操作");
        foreach (var r in draft.Rules)
        {
            var row = TableRow(); Cell(row, 0, r.Name); Cell(row, 1, r.Action.ToString());
            var proxy = draft.Proxies.FirstOrDefault(x => x.Id == r.ProxyId)?.Name ?? "—";
            Cell(row, 2, $"{proxy} · {(r.NetworkLock ? "网络锁已请求" : "无网络锁")}");
            Actions(row, () => EditRule(r), () => { draft = draft with { Rules = draft.Rules.Where(x => x.Id != r.Id).ToArray() }; Changed(); }); body.Children.Add(Card(row));
        }
    }
    static Grid TableRow()
    {
        var grid = new Grid(); grid.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(130) }); return grid;
    }
    static void Cell(Grid grid, int column, string value, bool header = false)
    {
        var text = Text(value, header ? 12 : 14, header ? Muted : Ink); text.TextWrapping = TextWrapping.NoWrap; text.TextTrimming = TextTrimming.CharacterEllipsis; text.VerticalAlignment = VerticalAlignment.Center; text.Margin = new Thickness(0, 0, 8, 0); text.ToolTip = value; Grid.SetColumn(text, column); grid.Children.Add(text);
    }
    void TableHeader(params string[] labels) { var grid = TableRow(); for (int i = 0; i < labels.Length; i++) Cell(grid, i, labels[i], true); grid.Margin = new Thickness(20, 0, 34, 12); body.Children.Add(grid); }
    static void Actions(Grid grid, Action edit, Action delete) { var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; buttons.Children.Add(Button("编辑", edit)); buttons.Children.Add(Button("删除", delete)); Grid.SetColumn(buttons, 3); grid.Children.Add(buttons); }

    void Configuration()
    {
        var p = new StackPanel(); p.Children.Add(Text(draft.Name, 20)); p.Children.Add(Text(dirty ? "有未保存草稿" : state is null ? "离线草稿，尚未保存" : "当前草稿与最近读取的已保存配置一致", 13, Muted));
        p.Children.Add(Text(state is null ? "已保存修订：未知；活动修订：未知" : $"已保存修订：{state.SavedRevision}；活动修订：{state.Engine.ActiveRevision}", 14));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 20, 0, 0) }; buttons.Children.Add(Button("验证草稿", async () => await RunBusy(ValidateDraft))); buttons.Children.Add(Button("保存草稿", async () => await RunBusy(Save), true)); buttons.Children.Add(Button("重新读取", async () => await RunBusy(() => Refresh(true)))); p.Children.Add(buttons); body.Children.Add(Card(p));
        body.Children.Add(Card(Text("保存仅提交配置草稿，不会启动引擎或证明网络策略已生效。私有网络默认绕过；回环流量豁免。", 14, Muted)));
    }
    void Toolbar(string text, Action action) { var p = new DockPanel { Margin = new Thickness(0, 0, 0, 18) }; var b = Button("＋  " + text, action, true); DockPanel.SetDock(b, Dock.Right); p.Children.Add(b); p.Children.Add(Text(dirty ? "未保存草稿" : "编辑会先保存在草稿中", 13, Muted)); body.Children.Add(p); }
    void Empty(string title, string detail) { var p = new StackPanel { Margin = new Thickness(0, 70, 0, 70) }; var t = Text(title, 18); t.HorizontalAlignment = HorizontalAlignment.Center; p.Children.Add(t); var d = Text(detail, 13, Muted); d.Margin = new Thickness(0, 10, 0, 0); d.HorizontalAlignment = HorizontalAlignment.Center; p.Children.Add(d); body.Children.Add(Card(p)); }
    void Changed() { dirty = true; Render(); }
    async Task RunBusy(Func<Task> operation)
    {
        if (Content is not UIElement root || !root.IsEnabled) return;
        root.IsEnabled = false;
        try { await operation(); }
        finally { root.IsEnabled = true; }
    }
    async Task Refresh(bool confirm)
    {
        if (confirm && dirty && MessageBox.Show(this, "重新读取将丢弃本窗口未保存的草稿。继续？", "Winflux", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { var response = await client.Send(ServiceOperations.GetState); Ensure(response); var incoming = PipeClient.Payload<WorkspaceState>(response); state = incoming; if (!dirty || confirm) { draft = incoming.SavedProfile ?? new Profile { Id = Guid.NewGuid(), Name = "默认配置" }; dirty = false; } Render(); }
        catch (Exception ex) { state = null; Render(); if (confirm) Error(ex); }
    }
    static void Ensure(ServiceResponse r) { if (!r.Success) throw new InvalidOperationException($"{r.Error?.Message ?? "服务拒绝请求"}（{r.Error?.Code ?? "未知错误"}{(r.Error?.Field is null ? "" : "，字段：" + r.Error.Field)}）"); }
    async Task ValidateDraft() { try { var errors = ContractValidation.Validate(draft); if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors.Select(x => $"{x.Field}: {x.Code}"))); var r = await client.Send(ServiceOperations.ValidateProfile, new SaveProfilePayload(draft), state?.SavedRevision); Ensure(r); MessageBox.Show(this, "服务验证通过。草稿尚未保存或生效。", "Winflux"); } catch (Exception ex) { Error(ex); } }
    async Task Save() { try { if (state is null) throw new InvalidOperationException("服务离线，无法保存；草稿仍保留在窗口中。"); var errors = ContractValidation.Validate(draft); if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors.Select(x => $"{x.Field}: {x.Code}"))); var r = await client.Send(ServiceOperations.SaveProfile, new SaveProfilePayload(draft), state.SavedRevision); Ensure(r); var saved = PipeClient.Payload<SaveProfileResult>(r); state = state with { SavedProfile = draft, SavedRevision = saved.SavedRevision, Engine = state.Engine with { ActiveRevision = r.ActiveRevision } }; dirty = false; Render(); MessageBox.Show(this, $"草稿已保存，修订 {saved.SavedRevision}。活动修订 {r.ActiveRevision}。", "Winflux"); } catch (Exception ex) { Error(ex); } }
    async Task Engine(string operation) { try { var r = await client.Send(operation); Ensure(r); await Refresh(false); } catch (Exception ex) { Error(ex); await Refresh(false); } }
    void Error(Exception ex) => MessageBox.Show(this, $"操作未完成：{ex.Message}\n未保存的输入仍保留。", "Winflux", MessageBoxButton.OK, MessageBoxImage.Warning);
    void DeleteProxy(Proxy proxy) { if (draft.Rules.Any(x => x.ProxyId == proxy.Id)) { MessageBox.Show(this, "该代理仍被规则引用。请先修改或删除相关规则。"); return; } draft = draft with { Proxies = draft.Proxies.Where(x => x.Id != proxy.Id).ToArray() }; Changed(); }
    void EditProxy(Proxy? old)
    {
        var dialog = new Editor(this, old is null ? "添加代理" : "编辑代理"); var name = dialog.Field("名称", old?.Name ?? ""); var kind = dialog.Choice("类型", Enum.GetNames<ProxyKind>(), old?.Kind.ToString() ?? "Socks5"); var host = dialog.Field("服务器", old?.Host ?? ""); var port = dialog.Field("端口", old?.Port.ToString() ?? ""); dialog.Note("认证凭据设置尚未开放；现有凭据引用不会被更改。");
        dialog.Save(() => { if (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(host.Text) || !int.TryParse(port.Text, out int n) || n < 1 || n > 65535) return "请填写名称、服务器以及 1–65535 的端口。"; var p = new Proxy { Id = old?.Id ?? Guid.NewGuid(), Name = name.Text.Trim(), Kind = Enum.Parse<ProxyKind>((string)kind.SelectedItem), Host = host.Text.Trim(), Port = n, SecretId = old?.SecretId }; var list = draft.Proxies.ToList(); if (old is null) list.Add(p); else list[list.FindIndex(x => x.Id == old.Id)] = p; draft = draft with { Proxies = list }; Changed(); return null; }); dialog.ShowDialog();
    }
    void EditRule(Rule? old)
    {
        if (old is not null && old.MatchKind != MatchKind.Executable) { MessageBox.Show(this, "此编辑器仅支持可执行文件规则；该规则未修改。"); return; }
        var dialog = new Editor(this, old is null ? "添加应用规则" : "编辑应用规则"); var name = dialog.Field("名称", old?.Name ?? ""); var path = dialog.Field("可执行文件完整路径", old?.MatchValue ?? ""); dialog.Extra("浏览 exe…", () => { var picker = new OpenFileDialog { Filter = "Windows 应用程序 (*.exe)|*.exe", CheckFileExists = true }; if (picker.ShowDialog(dialog) == true) path.Text = picker.FileName; });
        var action = dialog.Choice("动作", Enum.GetNames<RuleAction>(), old?.Action.ToString() ?? "Direct"); var proxy = dialog.Choice("代理（仅 Proxy 动作）", draft.Proxies.Select(x => x.Name + " · " + x.Id).ToArray(), draft.Proxies.FirstOrDefault(x => x.Id == old?.ProxyId) is { } selected ? selected.Name + " · " + selected.Id : null);
        var enabled = dialog.Check("启用规则", old?.Enabled ?? true); var children = dialog.Check("包含子进程", old?.IncludeChildren ?? false); var locked = dialog.Check("请求网络锁（驱动不可用时未生效）", old?.NetworkLock ?? false);
        dialog.Save(() => { if (string.IsNullOrWhiteSpace(name.Text) || !Path.IsPathFullyQualified(path.Text) || !path.Text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "请填写名称和完整的 .exe 路径。"; var a = Enum.Parse<RuleAction>((string)action.SelectedItem); if (a == RuleAction.Proxy && proxy.SelectedIndex < 0) return "Proxy 动作需要先添加并选择代理。"; if (a == RuleAction.Direct && locked.IsChecked == true) return "Direct 动作不能启用网络锁。"; var r = (old ?? new Rule { Id = Guid.NewGuid(), Name = "", MatchKind = MatchKind.Executable, MatchValue = "", Action = RuleAction.Direct }) with { Name = name.Text.Trim(), MatchValue = path.Text.Trim(), Action = a, ProxyId = a == RuleAction.Proxy ? draft.Proxies[proxy.SelectedIndex].Id : null, Enabled = enabled.IsChecked == true, IncludeChildren = children.IsChecked == true, NetworkLock = locked.IsChecked == true, AllowDirectOnProxyFailure = a != RuleAction.Direct && locked.IsChecked != true && (old?.AllowDirectOnProxyFailure ?? false) }; var list = draft.Rules.ToList(); if (old is null) list.Add(r); else list[list.FindIndex(x => x.Id == old.Id)] = r; draft = draft with { Rules = list }; Changed(); return null; }); dialog.ShowDialog();
    }
}

internal sealed class Editor : Window
{
    readonly StackPanel panel = new();
    public Editor(Window owner, string title) { Owner = owner; Title = title; Width = 520; Height = 650; WindowStartupLocation = WindowStartupLocation.CenterOwner; Background = Brushes.White; var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel }; panel.Margin = new Thickness(25); Content = scroll; }
    public TextBox Field(string label, string value) { Label(label); var box = new TextBox { Text = value, Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 12) }; panel.Children.Add(box); return box; }
    public ComboBox Choice(string label, string[] values, string? value) { Label(label); var box = new ComboBox { ItemsSource = values, SelectedItem = value, Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 12) }; panel.Children.Add(box); return box; }
    public CheckBox Check(string label, bool value) { var box = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 6, 0, 8) }; panel.Children.Add(box); return box; }
    public void Note(string text) => panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, Margin = new Thickness(0, 8, 0, 12) });
    public void Extra(string label, Action action) { var b = new Button { Content = label, Padding = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) }; b.Click += (_, _) => action(); panel.Children.Add(b); }
    public void Save(Func<string?> save) { var b = new Button { Content = "完成并保留为草稿", Background = Brushes.DodgerBlue, Foreground = Brushes.White, Padding = new Thickness(12), Margin = new Thickness(0, 18, 0, 0) }; b.Click += (_, _) => { try { string? error = save(); if (error is null) Close(); else MessageBox.Show(this, error, "请检查输入"); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "请检查输入"); } }; panel.Children.Add(b); }
    void Label(string text) => panel.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 0, 0, 5) });
}

