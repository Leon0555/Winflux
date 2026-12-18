using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AppRoute.Desktop;
internal static class Program
{
    [STAThread] public static void Main(string[] args)
    {
        if (args.Contains("--experimental-client-probe")) { Environment.ExitCode = ExperimentalProbe.Run(args, Console.OpenStandardInput(), Console.OpenStandardOutput(), ExperimentalProbe.CurrentIdentity, ExperimentalProbe.CreateRealClient).GetAwaiter().GetResult(); return; }
        if (args.Contains("--tray-fake-check")) { Environment.ExitCode = TrayChecks.Run(); return; }
        if (args.Contains("--experimental-fake-check")) { Environment.ExitCode = ExperimentalChecks.Run(); return; }
        if (args.Contains("--daily-test-captures")) { Environment.ExitCode = DailyTestCaptures.Run(args); return; }
        if (args.Contains("--offline-test")) { try { new PipeClient().Send(AppRoute.Contracts.ServiceOperations.GetState).GetAwaiter().GetResult(); Environment.ExitCode = 2; } catch (Exception) { Environment.ExitCode = 0; } return; }
        var app = new Application();
        var window = new MainWindow(args.Contains("--render-preview") || args.Contains("--smoke-test"), args.Contains("--development-preview"));
        if (args.Contains("--smoke-test")) { window.Show(); window.Close(); return; }
        var index = Array.IndexOf(args, "--render-preview");
        if (index >= 0)
        {
            if (index + 1 >= args.Length || !Path.IsPathFullyQualified(args[index + 1])) throw new ArgumentException("Preview requires an absolute PNG path.");
            window.Show(); window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(Path.GetDirectoryName(args[index + 1])!); using var stream = File.Create(args[index + 1]); encoder.Save(stream); window.Close(); return;
        }
        TrayController? tray = null;
        NativeTrayIcon? icon = null;
        try { icon = new NativeTrayIcon(); tray = new TrayController(window, icon, window.TrayRouting); } catch (Exception) { icon?.Dispose(); /* Continue with a normal taskbar window. */ }
        try { app.Run(window); } finally { tray?.Dispose(); }
    }
}
