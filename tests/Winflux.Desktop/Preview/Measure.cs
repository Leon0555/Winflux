using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Threading;
using Window = System.Windows.Window;
internal static class Measure
{
    internal static async Task Run(Window window, Action restore, string folder, string kind, Func<IEnumerable<int>> childIds)
    {
        var process = Process.GetCurrentProcess();
        var readyMs = Math.Round((DateTime.Now - process.StartTime).TotalMilliseconds);
        async Task<object> Sample()
        {
            var procs = childIds().Append(Environment.ProcessId).Distinct().Select(Process.GetProcessById).ToArray();
            try
            {
                var before = procs.Sum(p => p.TotalProcessorTime.TotalMilliseconds);
                var duration = Stopwatch.StartNew();
                await Task.Delay(3000);
                foreach (var p in procs)
                    p.Refresh();
                var alive = procs.Where(p => !p.HasExited).ToList();
                var cpu = alive.Sum(p => p.TotalProcessorTime.TotalMilliseconds) - before;
                return new
                {
                    count = alive.Count,
                    privateMB = Math.Round(alive.Sum(p => p.PrivateMemorySize64) / 1048576d, 1),
                    workingMB = Math.Round(alive.Sum(p => p.WorkingSet64) / 1048576d, 1),
                    cpuPercent = alive.Count != procs.Length ? (double?)null : Math.Round(cpu * 100 / duration.Elapsed.TotalMilliseconds / Environment.ProcessorCount, 3)
                };
            }
            finally
            {
                foreach (var p in procs)
                    p.Dispose();
            }
        }
        await Task.Delay(1500);
        var opened = await Sample();
        window.WindowState = System.Windows.WindowState.Minimized;
        await Task.Delay(1500);
        var hidden = !window.IsVisible;
        var tray = await Sample();
        var sw = Stopwatch.StartNew();
        restore();
        await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        var showMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
        Directory.CreateDirectory(folder);
        File.AppendAllText(Path.Combine(folder, kind + ".jsonl"), JsonSerializer.Serialize(new
        {
            at = DateTimeOffset.Now,
            readyMs,
            opened,
            hidden,
            tray,
            showMs
        }) + Environment.NewLine);
    }
}
