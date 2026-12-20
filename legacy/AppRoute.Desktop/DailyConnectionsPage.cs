using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AppRoute.Contracts;

namespace AppRoute.Desktop;

internal sealed class DailyConnectionsPage : StackPanel
{
    sealed record RecordRow(DailyConnection Record, Border View, Button Toggle, TextBlock Proxy, TextBlock Time, TextBlock Result);
    readonly TextBlock context = new() { TextWrapping = TextWrapping.Wrap, Foreground = DailyChrome.Muted, Margin = new Thickness(0, 0, 0, 12) };
    Guid? activeRun;
    bool stopped;
    readonly RoutingClient client; readonly Func<Guid, string?> upstreamName;
    const string ClearAllLabel = "清除全部已读记录";
    static readonly GridLength[] Widths = [new(1.2, GridUnitType.Star), new(1.7, GridUnitType.Star), new(1.1, GridUnitType.Star), new(.9, GridUnitType.Star)];
    readonly TextBox app = FilterField(), upstream = FilterField();
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), Foreground = DailyChrome.Muted };
    readonly TextBlock rows = new();
    readonly Button clear = DailyChrome.Button(ClearAllLabel);
    readonly StackPanel recordsList = new();
    readonly Dictionary<long, RecordRow> recordRows = new();
    internal StackPanel Commands { get; } = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    DailyConnectionsResult? snapshot; long generation; bool reading, clearing; string? lastRender;
    Guid? renderedEpoch;
    internal DailyConnectionsPage(RoutingClient client, Func<Guid, string?>? upstreamName = null)
    {
        this.client = client; this.upstreamName = upstreamName ?? (_ => null);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/AppRoute.Desktop;component/DailyStyles.xaml", UriKind.Relative) });
        AutomationProperties.SetAutomationId(this, "WinfluxPageConnections");
        AutomationProperties.SetAutomationId(app, "WinfluxConnectionsAppFilter"); AutomationProperties.SetName(app, "按应用路径筛选");
        AutomationProperties.SetAutomationId(upstream, "WinfluxConnectionsUpstreamFilter"); AutomationProperties.SetName(upstream, "按上游名称或标识筛选");
        AutomationProperties.SetAutomationId(clear, "WinfluxConnectionsClear"); AutomationProperties.SetAutomationId(status, "WinfluxConnectionsStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var filters = DailyChrome.Columns(new(1, GridUnitType.Star), new(1, GridUnitType.Star));
        filters.Margin = new Thickness(0, 0, 0, 14);
        var appFilter = Filter("搜索应用", app); appFilter.Margin = new Thickness(0, 0, 6, 0);
        var upstreamFilter = Filter("筛选代理", upstream); upstreamFilter.Margin = new Thickness(6, 0, 0, 0);
        DailyChrome.Put(filters, 0, appFilter); DailyChrome.Put(filters, 1, upstreamFilter); Children.Add(filters);
        app.TextChanged += (_, _) => Render(); upstream.TextChanged += (_, _) => Render();
        var refresh = DailyChrome.Button("刷新连接");
        refresh.Margin = new Thickness(0, 0, 8, 0);
        AutomationProperties.SetAutomationId(refresh, "WinfluxConnectionsRefresh");
        refresh.Click += async (_, _) => await Refresh();
        clear.Click += async (_, _) =>
        {
            var scope = ClearScope();
            if (scope is not null && MessageBox.Show(Window.GetWindow(this),
                "清除截至本次读取时的全部连接记录？筛选隐藏的记录也会清除。之后新增的记录会保留。",
                "清除连接记录", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                await Clear(scope);
        };
        Commands.Children.Add(refresh); Commands.Children.Add(clear);
        AutomationProperties.SetAutomationId(context, "WinfluxConnectionsContext");
        Children.Add(context);
        var records = new StackPanel();
        var rowsGroup = new GroupBox { BorderThickness = new Thickness(0), Padding = new Thickness(0), Content = recordsList };
        AutomationProperties.SetAutomationId(rowsGroup, "WinfluxConnectionsRows"); AutomationProperties.SetName(rowsGroup, "连接记录");
        records.Children.Add(rowsGroup);
        Children.Add(DailyChrome.Table(this, records, Widths, "时间", "应用", "代理", "代理握手")); Children.Add(status);
        Render();
    }
    static TextBox FilterField() => new() { Padding = new Thickness(8, 4, 8, 4), VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 40 };
    static StackPanel Filter(string label, TextBox input)
    {
        var group = new StackPanel();
        group.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) });
        group.Children.Add(input);
        return group;
    }
    internal async Task Refresh()
    {
        if (reading || clearing) return; reading = true; long token = ++generation;
        try
        {
            var result = await client.Send<DailyConnectionsResult>(DailyRoutingProtocol.GetConnections, new DailyGetConnectionsPayload(null, null, DailyRoutingProtocol.MaxConnectionResults));
            if (token != generation) return;
            snapshot = result; Render();
        }
        catch { if (token == generation) { snapshot = null; Render("服务不可用、版本不支持或回执无效，请刷新重试。"); } }
        finally { reading = false; }
    }
    internal DailyClearConnectionsPayload? ClearScope() => snapshot is { Availability: DailyConnectionAvailability.Available } current ? new(current.Epoch, current.ThroughSequence) : null;
    internal async Task Clear(DailyClearConnectionsPayload? scope = null)
    {
        var current = scope ?? ClearScope(); if (current is null || clearing) return;
        clearing = true; generation++; clear.IsEnabled = false; bool confirmed = false;
        try
        {
            var result = await client.Send<DailyClearConnectionsResult>(DailyRoutingProtocol.ClearConnections, current);
            if (result.Epoch != current.Epoch || result.ThroughSequence != current.ThroughSequence) throw new InvalidDataException("清除回执不匹配。");
            snapshot = null; confirmed = true; Render("清除已确认，正在读取新记录。");
        }
        catch { snapshot = null; Render("清除未确认或记录已过期，请刷新后重试。"); }
        finally { clearing = false; }
        if (confirmed) await Refresh();
    }
    void Render(string? notice = null)
    {
        clear.IsEnabled = !clearing && snapshot is { Availability: DailyConnectionAvailability.Available, ThroughSequence: > 0 };
        if (!clear.IsEnabled) clear.Content = ClearAllLabel;
        string? key = notice is null && snapshot is not null ? System.Text.Json.JsonSerializer.Serialize(snapshot) + "\n" + app.Text + "\n" + upstream.Text + "\n" + string.Join("\n", snapshot.Connections.Select(c => upstreamName(c.UpstreamId))) : null;
        if (key is not null && key == lastRender) return;
        lastRender = key;
        context.Text = stopped ? "分流已停止" : activeRun is null ? "分流状态待确认" : "";
        context.Visibility = activeRun is null ? Visibility.Visible : Visibility.Collapsed;
        var focusedRow = recordRows.Values.FirstOrDefault(row => row.Toggle.IsKeyboardFocusWithin);
        var unavailable = notice ?? (snapshot switch
        {
            null => "尚未读取连接记录。",
            { Availability: DailyConnectionAvailability.Unavailable } => "尚未采集或采集不可用；请检查运行和服务状态。",
            _ => null
        });
        if (unavailable is not null)
        {
            recordsList.Children.Clear(); recordRows.Clear(); renderedEpoch = null;
            status.Text = unavailable; rows.Text = "";
            if (focusedRow is not null) Keyboard.Focus(app);
            return;
        }
        var current = snapshot!;
        bool sameEpoch = renderedEpoch == current.Epoch;
        if (!sameEpoch) { recordsList.Children.Clear(); recordRows.Clear(); renderedEpoch = current.Epoch; }
        var filtered = current.Connections.Where(c => c.Executable.Contains(app.Text.Trim(), StringComparison.OrdinalIgnoreCase) && (c.UpstreamId.ToString().Contains(upstream.Text.Trim(), StringComparison.OrdinalIgnoreCase) || (upstreamName(c.UpstreamId) ?? "").Contains(upstream.Text.Trim(), StringComparison.OrdinalIgnoreCase))).ToArray();
        bool hasHiddenRows = filtered.Length < current.Connections.Count;
        if (filtered.Length > 0 && activeRun is null)
            context.Text += stopped ? "，以下均为历史记录。" : "，以下记录不能确认当前线路。";
        clear.Content = hasHiddenRows ? "清除全部（含隐藏记录）" : ClearAllLabel;
        status.Text = current.Connections.Count == 0 && !activeRun.HasValue ? "暂无代理握手记录。" :
            activeRun.HasValue && !hasHiddenRows && filtered.All(c => c.RunId != activeRun) ? "本次运行暂无代理握手记录。请让目标应用新建连接。" :
            filtered.Length == 0 ? "没有符合筛选的记录。" :
            hasHiddenRows ? $"显示 {filtered.Length} / {current.Connections.Count} 条近期记录。" : $"显示 {filtered.Length} 条近期记录。";
        rows.Text = string.Join("\n\n", filtered.Select(c => $"{c.ObservedAt.ToLocalTime():g} · {c.Executable}\n规则 {c.RuleId} · 代理 · 上游 {c.UpstreamId}\n{(c.Outcome == DailyConnectionOutcome.Succeeded ? "代理握手成功" : "代理握手失败")}"));
        var visible = filtered.Select(record => record.Sequence).ToHashSet();
        foreach (var sequence in recordRows.Keys.Where(sequence => !visible.Contains(sequence)).ToArray())
        {
            recordsList.Children.Remove(recordRows[sequence].View);
            recordRows.Remove(sequence);
        }
        for (int index = 0; index < filtered.Length; index++)
        {
            var record = filtered[index];
            if (!recordRows.TryGetValue(record.Sequence, out var row) || row.Record != record)
            {
                if (row is not null) recordsList.Children.Remove(row.View);
                recordRows[record.Sequence] = row = BuildRecord(record);
            }
            row.Proxy.Text = upstreamName(record.UpstreamId) ?? "未知代理";
            bool history = activeRun.HasValue && record.RunId != activeRun;
            row.Time.Text = (history ? "历史 · " : "") + record.ObservedAt.ToLocalTime().ToString("HH:mm:ss");
            row.Result.Foreground = record.RunId != activeRun ? DailyChrome.Muted :
                record.Outcome == DailyConnectionOutcome.Succeeded ? DailyChrome.Success : DailyChrome.Danger;
            AutomationProperties.SetHelpText(row.Toggle, $"{row.Time.Text}，代理：{row.Proxy.Text}");
            if (index < recordsList.Children.Count && recordsList.Children[index] == row.View) continue;
            recordsList.Children.Remove(row.View);
            recordsList.Children.Insert(index, row.View);
        }
        if (focusedRow is not null && !focusedRow.Toggle.IsKeyboardFocusWithin)
            Keyboard.Focus(sameEpoch && recordRows.TryGetValue(focusedRow.Record.Sequence, out var currentRow) ? currentRow.Toggle : app);
    }

    static RecordRow BuildRecord(DailyConnection c)
    {
        string application = DailyPage.ApplicationTitle(Path.GetFileName(c.Executable));
        string outcome = c.Outcome == DailyConnectionOutcome.Succeeded ? "成功" : "失败";
        var details = new TextBlock
        {
            Text = $"时间：{c.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n路径：{c.Executable}\n规则：{c.RuleId}\n上游：{c.UpstreamId}\n代理名称按当前可信配置显示，历史配置可能不同。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 4, 14, 10), Visibility = Visibility.Collapsed, Foreground = DailyChrome.Muted
        };
        var columns = DailyChrome.Columns(Widths);
        var time = DailyChrome.Cell();
        DailyChrome.Put(columns, 0, time);
        DailyChrome.Put(columns, 1, DailyChrome.Cell(application, true));
        var proxy = DailyChrome.Cell();
        DailyChrome.Put(columns, 2, proxy);
        var result = DailyChrome.Cell(outcome);
        var disclosure = new DockPanel();
        var arrow = DailyChrome.Glyph("\uE70D");
        DockPanel.SetDock(arrow, Dock.Right); disclosure.Children.Add(arrow); disclosure.Children.Add(result);
        DailyChrome.Put(columns, 3, disclosure);
        var expand = DailyChrome.Button(application, appearance: Wpf.Ui.Controls.ControlAppearance.Transparent);
        expand.Content = columns;
        expand.HorizontalAlignment = expand.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        expand.BorderThickness = expand.Padding = new Thickness(0);
        expand.MinHeight = 46;
        AutomationProperties.SetName(expand, $"{application}，代理握手{outcome}。查看记录详情");
        expand.Click += (_, _) =>
        {
            bool open = details.Visibility != Visibility.Visible;
            details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            arrow.Text = open ? "\uE70E" : "\uE70D";
            AutomationProperties.SetName(expand, $"{application}，代理握手{outcome}。{(open ? "收起" : "查看")}记录详情");
        };
        var panel = new StackPanel(); panel.Children.Add(expand); panel.Children.Add(details);
        var item = DailyChrome.TableRow(panel); item.Padding = new Thickness(0);
        return new(c, item, expand, proxy, time, result);
    }
    internal void SetRouting(ExperimentalRunState? state, Guid? runId)
    {
        var run = state == ExperimentalRunState.Running && runId != Guid.Empty ? runId : null;
        bool isStopped = state is ExperimentalRunState.Idle or ExperimentalRunState.Stopped;
        if (activeRun == run && stopped == isStopped) return;
        activeRun = run;
        stopped = isStopped;
        lastRender = null;
        Render();
    }
    internal string TestContext => context.Text;
    internal int TestMutedCount => recordRows.Values.Count(row => row.Result.Foreground == DailyChrome.Muted);
    internal int TestHistoryCount => recordRows.Values.Count(row => row.Time.Text.StartsWith("历史", StringComparison.Ordinal));
    internal void RefreshNames() => Render();
    internal string TestStatus => status.Text;
    internal string TestClearLabel => (string)clear.Content;
    internal string TestRows => rows.Text;
    internal UIElement? TestFirstRecord => recordsList.Children.Count > 0 ? recordsList.Children[0] : null;
    internal void TestFilter(string application, string proxy) { app.Text = application; upstream.Text = proxy; }
}
