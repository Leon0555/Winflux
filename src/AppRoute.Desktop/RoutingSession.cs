using System.Windows;
using System.Windows.Controls;

namespace AppRoute.Desktop;
internal interface IRoutingPage
{
    UIElement View { get; }
    UIElement? HeaderActions => null;
    void ConfigureDaily();
    void SelectSection(string section);
    Task Refresh();
}
internal sealed record TrayRoutingState(string Text, bool CanStart, bool CanStop);
internal interface IRoutingTray
{
    event Action<TrayRoutingState>? TrayStateChanged;
    TrayRoutingState GetTrayState();
    Task TrayRefresh(); Task TrayStart(); Task TrayStop();
}
internal sealed class RoutingSession : Grid, IRoutingPage, IRoutingTray
{
    readonly Func<int> selectVersion; readonly Func<int, IRoutingPage> createPage;
    readonly TextBlock message = new() { Text = "正在核验服务版本。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    readonly ContentControl headerActions = new();
    IRoutingPage? selected; bool selecting;
    public event Action<TrayRoutingState>? TrayStateChanged; string section = "运行状态";
    public UIElement View => this;
    public UIElement HeaderActions => headerActions;
    internal RoutingSession(Func<int>? selectVersion = null, Func<int, IRoutingPage>? createPage = null)
    {
        this.selectVersion = selectVersion ?? WindowsBrokerInspector.ReadTrustedVersion;
        this.createPage = createPage ?? CreateTrusted;
        var panel = new StackPanel(); panel.Children.Add(message); var retry = new Button { Content = "刷新状态", Padding = new Thickness(10, 6, 10, 6), HorizontalAlignment = HorizontalAlignment.Left }; retry.Click += async (_, _) => await Refresh(); panel.Children.Add(retry); Children.Add(panel);
    }
    static IRoutingPage CreateTrusted(int version) => version switch
    {
        2 => new ExperimentalPage(new ExperimentalClient(new ExperimentalPipeTransport(new WindowsBrokerInspector(2), 2))),
        3 => new DailyPage(new DailyClient(new ExperimentalPipeTransport(new WindowsBrokerInspector(3), 3))),
        _ => throw new InvalidOperationException("未知服务版本。")
    };
    public void ConfigureDaily() { }
    public void SelectSection(string section) { this.section = section; selected?.SelectSection(section); }
    void ForwardTrayState(TrayRoutingState value) => TrayStateChanged?.Invoke(value);
    public TrayRoutingState GetTrayState() => (selected as IRoutingTray)?.GetTrayState() ?? new("服务未就绪", false, false);
    public async Task TrayRefresh() { await Refresh(); TrayStateChanged?.Invoke(GetTrayState()); }
    public Task TrayStart() => (selected as IRoutingTray)?.TrayStart() ?? Task.CompletedTask;
    public Task TrayStop() => (selected as IRoutingTray)?.TrayStop() ?? Task.CompletedTask;
    public async Task Refresh()
    {
        if (selected is not null) { await selected.Refresh(); return; }
        if (selecting) return; selecting = true; message.Text = "正在核验服务版本。";
        try
        {
            int version = await Task.Run(selectVersion);
            if (version is not (2 or 3)) throw new InvalidOperationException("未知服务版本。");
            var page = createPage(version); page.ConfigureDaily(); page.SelectSection(section); selected = page;
            headerActions.Content = page.HeaderActions;
            if (page is IRoutingTray tray) tray.TrayStateChanged += ForwardTrayState;
            Children.Clear(); Children.Add(page.View); await page.Refresh();
        }
        catch { message.Text = "实验服务未运行、未安装或身份无法核验。请检查服务后刷新；不会切换到其他版本。"; }
        finally { selecting = false; }
    }
}
