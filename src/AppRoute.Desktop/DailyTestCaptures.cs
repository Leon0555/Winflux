using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AppRoute.Contracts;

namespace AppRoute.Desktop;
// Explicit test-only entry: all service responses are in memory.
internal static class DailyTestCaptures
{
    sealed class Transport(IExperimentalTransport inner, IExperimentalTransport probe, Guid rule, Guid upstream, Guid secondRule, Guid secondUpstream, Guid run) : IExperimentalTransport
    {
        readonly Guid epoch = Guid.NewGuid();
        readonly Guid previousRun = Guid.NewGuid();
        readonly DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        public Task<byte[]> Exchange(byte[] bytes)
        {
            var request = DailyRoutingProtocol.Parse<ExperimentalRequest>(bytes);
            if (request.Operation == DailyRoutingProtocol.TestUpstream) return probe.Exchange(bytes);
            if (request.Operation != DailyRoutingProtocol.GetConnections) return inner.Exchange(bytes);
            var result = new DailyConnectionsResult { Availability = DailyConnectionAvailability.Available, Epoch = epoch, ThroughSequence = 2, Connections = [new() { Sequence = 2, ObservedAt = observedAt, RunId = run, RuleId = rule, Executable = @"C:\QA\msedge.exe", UpstreamId = upstream, Action = ExperimentalAction.Proxy, Outcome = DailyConnectionOutcome.Succeeded }, new() { Sequence = 1, ObservedAt = observedAt.AddMinutes(-10), RunId = previousRun, RuleId = secondRule, Executable = @"C:\QA\firefox.exe", UpstreamId = secondUpstream, Action = ExperimentalAction.Proxy, Outcome = DailyConnectionOutcome.Succeeded }] };
            var response = new ExperimentalResponse { Version = new(3, 0), RequestId = request.RequestId, Success = true, Payload = JsonSerializer.SerializeToElement(result, DailyRoutingProtocol.CreateJsonOptions()) };
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(response, DailyRoutingProtocol.CreateJsonOptions()));
        }
    }
    internal static int Run(string[] args)
    {
        try
        {
            int index = Array.IndexOf(args, "--daily-test-captures"); if (index + 1 >= args.Length || !Path.IsPathFullyQualified(args[index + 1])) throw new ArgumentException("需要绝对截图目录。");
            string output = args[index + 1]; Directory.CreateDirectory(output); var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Guid proxy = Guid.NewGuid(), secondProxy = Guid.NewGuid(), rule = Guid.NewGuid(), secondRule = Guid.NewGuid(), run = Guid.NewGuid();
            var config = new DailyConfiguration { SchemaVersion = 3, Upstreams = [new() { Id = proxy, Name = "办公代理", Kind = ExperimentalProxyKind.Socks5, Ipv4 = "192.0.2.10", Port = 1080 }, new() { Id = secondProxy, Name = "备用代理", Kind = ExperimentalProxyKind.HttpConnect, Ipv4 = "192.0.2.20", Port = 8080 }], Rules = [new() { Id = rule, Executable = @"C:\QA\msedge.exe", Enabled = true, Action = ExperimentalAction.Proxy, UpstreamId = proxy }, new() { Id = Guid.NewGuid(), Executable = @"C:\QA\WindowsTerminal.exe", Enabled = true, Action = ExperimentalAction.Direct, UpstreamId = null }, new() { Id = secondRule, Executable = @"C:\QA\firefox.exe", Enabled = true, Action = ExperimentalAction.Proxy, UpstreamId = secondProxy }], Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true } };
            var fake = new DailyChecks.Fake { State = new() { State = ExperimentalRunState.Running, RunId = run, SavedRevision = 1, SavedConfiguration = config, ActiveSavedRevision = 1, ActiveConfiguration = config, ActivePublicationId = Guid.NewGuid(), NativeRevision = 1, ApplyPhase = DailyApplyPhase.None } };
            var applyTransport = new DailyChecks.ApplyFake(fake);
            var probe = new DailyChecks.UpstreamTestFake(fake);
            var page = new DailyPage(new DailyClient(new Transport(applyTransport, probe, rule, proxy, secondRule, secondProxy, run)), () => BrokerAvailability.Running);
            var window = new MainWindow(false, dailyOverride: page);
            bool defaultWindow = args.Contains("--default-window");
            bool minimumWindow = args.Contains("--minimum-window");
            if (defaultWindow && minimumWindow) throw new ArgumentException("只能选择一种窗口尺寸。");
            if (!defaultWindow) { window.Width = window.MinWidth; window.Height = window.MinHeight; }
            window.Show(); Pump();
            var content = (FrameworkElement)window.Content;
            if (!defaultWindow && !minimumWindow) { window.Width += 900 - content.ActualWidth; window.Height += 600 - content.ActualHeight; Pump(); }
            double captureDpi = args.Contains("--render-150-percent") ? 144 : 96;
            int captureWidth = (int)Math.Ceiling(content.ActualWidth * captureDpi / 96), captureHeight = (int)Math.Ceiling(content.ActualHeight * captureDpi / 96);
            Console.WriteLine($"Window {window.ActualWidth:0.##} x {window.ActualHeight:0.##} DIP; image {captureWidth} x {captureHeight}; display {VisualTreeHelper.GetDpi(content).PixelsPerInchX:0.##} DPI; render {captureDpi} DPI");
            void Capture(string name) { window.UpdateLayout(); Pump(); var bitmap = new RenderTargetBitmap(captureWidth, captureHeight, captureDpi, captureDpi, PixelFormats.Pbgra32); bitmap.Render(content); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var file = File.Create(Path.Combine(output, name + ".png")); encoder.Save(file); }
            if (args.Contains("--failure-only"))
            {
                fake.State = new() { State = ExperimentalRunState.Stopped, RunId = run, SavedRevision = 1, SavedConfiguration = config, ApplyPhase = DailyApplyPhase.None, ReasonCode = "daily_driver_open_failed_1450" };
                page.Refresh().GetAwaiter().GetResult(); Pump(); Capture("driver-failed");
                page.TestToggleFailureDetails(); Capture("driver-details");
                window.NavigateDaily("连接"); Pump(); Capture("connections-stopped");
                window.Close(); app.Shutdown(); return 0;
            }
            Capture("overview"); foreach (var (section, name) in new[] { ("代理服务器", "proxies"), ("应用规则", "rules"), ("连接", "connections"), ("设置", "settings") }) { window.NavigateDaily(section); Pump(); Capture(name); }
            window.NavigateDaily("连接"); Pump(); page.TestFilterConnections("msedge.exe"); Capture("connections-filtered"); page.TestFilterConnections("");
            var running = fake.State; fake.State = new() { State = ExperimentalRunState.Stopped, SavedRevision = 1, SavedConfiguration = config, ApplyPhase = DailyApplyPhase.None }; page.Refresh().GetAwaiter().GetResult(); window.NavigateDaily("运行状态"); Pump(); Capture("overview-stopped"); fake.State = running; page.Refresh().GetAwaiter().GetResult();
            window.NavigateDaily("代理服务器"); page.TestAddProxyFromUser(); Pump(); Capture("proxy-edit"); page.TestCancelEditor();
            page.TestProxy(proxy).GetAwaiter().GetResult();
            probe.Outcome = DailyTestOutcome.Failed; probe.Reason = "probe_connect_failed";
            page.TestProxy(secondProxy).GetAwaiter().GetResult(); Capture("proxy-test-results");
            window.NavigateDaily("应用规则"); page.TestExpandRule(rule); Pump(); Capture("rule-edit");
            page.TestSetAction(rule, ExperimentalAction.Direct); page.TestSetAction(rule, ExperimentalAction.Proxy); page.TestFinishEditor(); Pump(); Capture("rule-validation"); page.TestCancelEditor();
            page.TestExpandRule(rule); page.TestRequestDelete(); Capture("rule-delete"); page.TestCancelDelete(); page.TestCancelEditor();
            page.TestExpandRule(rule); page.TestSelectUpstream(rule, secondProxy); page.TestFinishEditor();
            page.TestApply().GetAwaiter().GetResult(); page.Refresh().GetAwaiter().GetResult(); Capture("apply-rejected");
            applyTransport.Mode = "accept";
            page.TestApply().GetAwaiter().GetResult();
            var receipt = applyTransport.Receipt ?? throw new InvalidOperationException("测试应用未获受理。");
            var submitted = page.TestDraft();
            fake.State = running with { State = ExperimentalRunState.Unknown, SavedRevision = receipt.SavedRevision, SavedConfiguration = submitted, ActiveSavedRevision = null, NativeRevision = null, ActiveConfiguration = null, ActivePublicationId = null, ApplyOperationId = receipt.OperationId, ApplyPhase = DailyApplyPhase.Applying };
            page.Refresh().GetAwaiter().GetResult(); Capture("apply-waiting");
            fake.State = running with { SavedRevision = receipt.SavedRevision, SavedConfiguration = submitted, ActiveSavedRevision = receipt.SavedRevision, NativeRevision = receipt.SavedRevision, ActiveConfiguration = submitted, ActivePublicationId = Guid.NewGuid(), ApplyOperationId = receipt.OperationId, ApplyPhase = DailyApplyPhase.Confirmed };
            page.Refresh().GetAwaiter().GetResult(); Capture("apply-confirmed");
            page.TestRename(secondProxy, "备用代理（新名称）"); applyTransport.Mode = "unknown";
            page.TestApply().GetAwaiter().GetResult(); Capture("apply-unknown");
            window.Close(); app.Shutdown(); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
}
