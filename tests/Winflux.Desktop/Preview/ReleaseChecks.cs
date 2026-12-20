using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Runtime.InteropServices;

internal sealed partial class Program
{
    // GetProcessInfos excludes Crashpad. Also inspect descendants of this isolated test process.
    static int[] Children()
    {
        var all = AppProcesses.Snapshot().Where(p => p.name.Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase)).ToList();
        var ids = new HashSet<int> { Environment.ProcessId };
        while (all.RemoveAll(p => ids.Contains(p.parent) && ids.Add(p.pid)) > 0)
        {
        }
        ids.Remove(Environment.ProcessId);
        return ids.Order().ToArray();
    }
    static double Private(int[] ids)
    {
        double total = 0;
        foreach (var id in ids.Append(Environment.ProcessId))
        {
            using var p = Process.GetProcessById(id);
            total += p.PrivateMemorySize64;
        }
        return Math.Round(total / 1048576, 1);
    }
    Task<string> Js(string src) => web!.CoreWebView2.ExecuteScriptAsync(src);

    void CheckBrand(System.Windows.Window target)
    {
        if (!tray.Visible || tray.Icon != orangeIcon || target.Icon is not System.Windows.Media.Imaging.BitmapImage icon ||
           icon.UriSource.LocalPath != Path.Combine(AppContext.BaseDirectory, "Winflux.ico"))
            throw new InvalidOperationException("Unexpected Winflux brand icon");
    }

    async Task TestRelease()
    {
        CheckBrand(window!);
        window!.WindowState = System.Windows.WindowState.Minimized;
        await Task.Delay(350);
        if (!tray.Visible || window.IsVisible)
            throw new InvalidOperationException("Tray minimize failed");
        Restore();
        await Task.Delay(300);
        CheckBrand(window);
        if (!window.IsVisible)
            throw new InvalidOperationException("Tray restore failed");
        var cases = new[]{
            ("draft","document.querySelector('[data-page=\"规则\"]').click()","document.querySelector('[role=switch]').click()"),
            ("editor","document.querySelector('[data-page=\"代理\"]').click()","Array.from(document.querySelectorAll('main button')).find(b=>b.textContent.includes('添加代理')).click()"),
            ("reopen","document.querySelector('dialog button')?.click()","document.querySelector('[data-page=\"连接\"]').click()")
        };
        foreach (var (step, first, second) in cases)
        {
            await Js(first);
            await Task.Delay(200);
            await Js(second);
            await Task.Delay(350);
            if (step == "editor")
            {
                await Js("(()=>{let el=document.querySelector('dialog input');Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(el,'未提交的代理');el.dispatchEvent(new Event('input',{bubbles:true}))})()");
            }
            await Task.Delay(900);
            var before = await Js("window.sessionForTray()");
            if (before == "null" || (step == "draft" && await Js("document.body.innerText.includes('待应用')") != "true") ||
               (step == "editor" && await Js("document.querySelector('dialog input')?.value==='未提交的代理'") != "true") ||
               (step == "reopen" && await Js("document.querySelector('h1').textContent==='连接'") != "true"))
                throw new InvalidOperationException("Missing scenario " + step);
            var ids = web!.CoreWebView2.Environment.GetProcessInfos().Select(p => p.ProcessId).Union(Children()).Order().ToArray();
            if (ids.Length == 0)
                throw new InvalidOperationException("No browser observed");
            var opened = Private(ids);
            var tracked = ids.Select(Process.GetProcessById).ToArray();
            var sw = Stopwatch.StartNew();
            window!.Close();
            await closing!;
            var closeMs = sw.ElapsedMilliseconds;
            foreach (var proc in tracked)
            {
                if (!proc.HasExited)
                    await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
                proc.Dispose();
            }
            using var host = Process.GetCurrentProcess();
            var cpu = host.TotalProcessorTime;
            var idle = Stopwatch.StartNew();
            await Task.Delay(2000);
            var cpuPercent = Math.Round(100 * (host.TotalProcessorTime - cpu).TotalMilliseconds / idle.Elapsed.TotalMilliseconds / Environment.ProcessorCount, 3);
            var remaining = Children();
            var trayMB = Private(remaining);
            if (remaining.Length != 0 || !tray.Visible || window != null || web != null)
                throw new InvalidOperationException("Release incomplete");
            bool orangeTray = tray.Icon == orangeIcon;
            if (!orangeTray)
                throw new InvalidOperationException("Unexpected tray icon");
            sw.Restart();
            await Open();
            var reopenMs = sw.ElapsedMilliseconds;
            await Task.Delay(160);
            CheckBrand(window!);
            var restored = await Js("window.sessionForTray()") == before;
            if (step == "editor")
                restored &= await Js("document.querySelector('dialog input')?.value==='未提交的代理'") == "true";
            File.AppendAllText(Path.Combine(output, "release.jsonl"), JsonSerializer.Serialize(new
            {
                step,
                opened,
                ids,
                normalExit = true,
                remaining,
                trayMB,
                cpuPercent,
                closeMs,
                reopenMs,
                restored,
                orangeTray
            }) + Environment.NewLine);
            if (!restored)
                throw new InvalidOperationException("State lost on " + step);
        }
        // Exercise the same restore path before the close callback has finished.
        var prior = await Js("window.sessionForTray()");
        window!.Close();
        await Open();
        if (!ready || !window!.IsVisible || await Js("window.sessionForTray()") != prior)
            throw new InvalidOperationException("Immediate restore failed");
        File.WriteAllText(Path.Combine(output, "quick-restore.txt"), "PASS");
        Exit();
    }
}
