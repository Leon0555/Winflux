using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AppRoute.Contracts;

namespace AppRoute.Desktop;
internal static class DailyConnectionsChecks
{
    sealed class Fake : IExperimentalTransport
    {
        internal Guid Epoch = Guid.NewGuid(); internal List<DailyConnection> Items = []; internal long Watermark; internal bool Offline, Unavailable, Invalid, Delay; internal DailyClearConnectionsPayload? Cleared;
        TaskCompletionSource<byte[]>? pending; byte[]? delayed;
        public Task<byte[]> Exchange(byte[] bytes)
        {
            if (Offline) throw new System.IO.IOException();
            var request = DailyRoutingProtocol.Parse<ExperimentalRequest>(bytes); object result;
            if (request.Operation == DailyRoutingProtocol.ClearConnections)
            {
                Cleared = DailyRoutingProtocol.Parse<DailyClearConnectionsPayload>(Encoding.UTF8.GetBytes(request.Payload.GetRawText()));
                Items.RemoveAll(c => c.Sequence <= Cleared.ThroughSequence); result = new DailyClearConnectionsResult(Cleared.Epoch, Cleared.ThroughSequence);
            }
            else result = new DailyConnectionsResult { Availability = Unavailable ? DailyConnectionAvailability.Unavailable : DailyConnectionAvailability.Available, Epoch = Invalid ? Guid.Empty : Epoch, ThroughSequence = Watermark, Connections = Unavailable ? [] : Items.ToArray() };
            var response = new ExperimentalResponse { Version = new(3, 0), RequestId = request.RequestId, Success = true, Payload = JsonSerializer.SerializeToElement(result, DailyRoutingProtocol.CreateJsonOptions()) };
            var output = JsonSerializer.SerializeToUtf8Bytes(response, DailyRoutingProtocol.CreateJsonOptions());
            if (Delay) { Delay = false; delayed = output; pending = new(); return pending.Task; }
            return Task.FromResult(output);
        }
        internal void Complete() => pending!.SetResult(delayed!);
    }
    internal static void Run()
    {
        static void Wait(Task task) => task.GetAwaiter().GetResult();
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var fake = new Fake();
        var empty = new DailyConnectionsPage(new DailyClient(fake));
        empty.SetRouting(ExperimentalRunState.Stopped, null); Wait(empty.Refresh());
        if (empty.TestStatus.Contains("新建连接") || !empty.TestContext.Contains("已停止")) throw new Exception("stopped empty guidance");
        empty.SetRouting(ExperimentalRunState.Running, Guid.NewGuid());
        if (!empty.TestStatus.Contains("新建连接")) throw new Exception("live empty guidance missing");
        DailyConnection Record(long seq, string path, Guid proxy) => new() { Sequence = seq, ObservedAt = DateTimeOffset.UtcNow, RunId = Guid.NewGuid(), RuleId = Guid.NewGuid(), Executable = path, UpstreamId = proxy, Action = ExperimentalAction.Proxy, Outcome = DailyConnectionOutcome.Succeeded };
        fake.Items.Add(Record(1, @"C:\a.exe", a)); fake.Items.Add(Record(2, @"C:\b.exe", b)); fake.Watermark = 2;
        Wait(empty.Refresh());
        if (empty.TestHistoryCount != 2 || !empty.TestStatus.Contains("本次运行暂无")) throw new Exception("previous runs obscure empty run");
        empty.SetRouting(ExperimentalRunState.Running, fake.Items[1].RunId);
        if (empty.TestHistoryCount != 1 || empty.TestMutedCount != 1 || empty.TestContext.Length != 0) throw new Exception("mixed runs mislabeled");
        empty.SetRouting(ExperimentalRunState.Stopped, fake.Items[1].RunId);
        if (empty.TestMutedCount != 2 || !empty.TestContext.Contains("历史记录")) throw new Exception("stopped display still shows current connections");
        empty.SetRouting(ExperimentalRunState.Unknown, fake.Items[1].RunId);
        if (empty.TestHistoryCount != 0 || empty.TestMutedCount != 2 || !empty.TestContext.Contains("待确认")) throw new Exception("unknown routing made a current run claim");
        var page = new DailyConnectionsPage(new DailyClient(fake)); Wait(page.Refresh()); var firstRecord = page.TestFirstRecord; Wait(page.Refresh()); if (firstRecord is null || !ReferenceEquals(firstRecord, page.TestFirstRecord)) throw new Exception("unchanged connection read rebuilt focusable rows"); page.TestFilter("a.exe", ""); if (!page.TestRows.Contains("a.exe") || page.TestRows.Contains("b.exe")) throw new Exception("application filter");
        page.TestFilter("", b.ToString()); if (!page.TestRows.Contains("b.exe") || page.TestRows.Contains("a.exe")) throw new Exception("upstream filter");
        if (page.TestStatus != "显示 1 / 2 条近期记录。" || page.TestClearLabel != "清除全部（含隐藏记录）" ||
            page.ClearScope()?.ThroughSequence != 2) throw new Exception("filter must display the full clear scope");
        page.TestFilter("no-match.exe", "");
        if (page.TestRows.Length != 0 || page.TestClearLabel != "清除全部（含隐藏记录）") throw new Exception("empty filter hides the clear scope");
        page.TestFilter("", ""); fake.Delay = true; Task old = page.Refresh(); Wait(page.Clear()); fake.Items.Add(Record(3, @"C:\new.exe", a)); fake.Watermark = 3; fake.Complete(); Wait(old); Wait(page.Refresh());
        if (fake.Cleared?.Epoch != fake.Epoch || fake.Cleared.ThroughSequence != 2 || !page.TestRows.Contains("new.exe") || page.TestRows.Contains("a.exe") ||
            page.TestClearLabel != "清除全部已读记录") throw new Exception("clear watermark, stale read, or unfiltered scope label");
        var confirmedScope = page.ClearScope()!; fake.Items.Add(Record(4, @"C:\QA\later.exe", b)); fake.Watermark = 4; Wait(page.Refresh()); Wait(page.Clear(confirmedScope)); if (fake.Cleared?.ThroughSequence != 3 || !page.TestRows.Contains("later.exe")) throw new Exception("confirmation watermark advanced during dialog");
        var openRow = (Border)page.TestFirstRecord!;
        var openPanel = (StackPanel)openRow.Child;
        ((Button)openPanel.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var openDetails = (TextBlock)openPanel.Children[1];
        fake.Items.Add(Record(5, @"C:\QA\newer.exe", a)); fake.Watermark = 5;
        Wait(page.Refresh());
        if (!ReferenceEquals(openRow, page.TestFirstRecord) || openDetails.Visibility != Visibility.Visible || !page.TestRows.Contains("newer.exe"))
            throw new Exception("new connection lost the existing open detail row");
        fake.Epoch = Guid.NewGuid(); Wait(page.Refresh());
        if (ReferenceEquals(openRow, page.TestFirstRecord) || ((StackPanel)((Border)page.TestFirstRecord!).Child).Children[1].Visibility != Visibility.Collapsed)
            throw new Exception("new connection epoch inherited the prior disclosure state");
        fake.Unavailable = true; Wait(page.Refresh()); if (!page.TestStatus.Contains("采集不可用")) throw new Exception("capture unavailable");
        fake.Unavailable = false; fake.Invalid = true; Wait(page.Refresh()); if (!page.TestStatus.Contains("回执无效")) throw new Exception("invalid receipt");
        fake.Invalid = false; fake.Offline = true; Wait(page.Refresh()); if (!page.TestStatus.Contains("服务不可用")) throw new Exception("offline");
    }
}
