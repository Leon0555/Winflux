using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

// No service client, single-instance event, production profile or driver is linked.
internal static class WindowBridge
{
    [DllImport("user32.dll")]
    static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    sealed class Fragmented(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..1], cancellationToken);
    }

    static async Task Framing()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"text\":\"代理🌤\"}\n{\"text\":\"换线\"}\n");
        foreach (var stream in new MemoryStream[] { new(bytes), new Fragmented(bytes) })
        {
            var values = new List<string?>();
            await WindowSession.ReadLoop(stream, item =>
            {
                values.Add(item.GetProperty("text").GetString());
                return Task.CompletedTask;
            }, default);
            Require(values.SequenceEqual(["代理🌤", "换线"]), "UTF-8 split and joined frames");
        }
        foreach (var invalid in new[] { bytes[..^1], "[]\n"u8.ToArray(), new byte[8 * 1024 * 1024 + 1] })
        {
            try
            {
                await WindowSession.ReadLoop(new MemoryStream(invalid), _ => Task.CompletedTask, default);
                throw new Exception("invalid frame accepted");
            }
            catch (InvalidDataException) { }
        }
        Require(true, "truncation, invalid types and oversized frames rejected");
        var view = JsonSerializer.SerializeToElement(new
        {
            page = "连接", filter = new { path = "test", password = "never-return-this" },
            manualRail = (bool?)null, onlyThisRun = true, ruleQuery = "", collapsed = new[] { "one" },
            config = "never-return-this", login = "never-return-this"
        });
        var snapshot = JsonSerializer.Serialize(TrayView.Capture(view));
        Require(snapshot.Contains("test") && !snapshot.Contains("never-return-this"), "view checkpoint excludes credentials and configuration");
        var valid = JsonSerializer.SerializeToElement(new { theme = "system", palette = "blue", auto = true });
        Require(WindowPreferences.Parse(valid) == new WindowPreferences("system", "blue", true), "explicit startup preference");
        try
        {
            WindowPreferences.Parse(JsonSerializer.SerializeToElement(new { theme = "unknown", palette = "blue", auto = true }));
            throw new Exception("unknown theme accepted");
        }
        catch (InvalidDataException) { }
        Require(true, "unrecognized preferences rejected");
    }

    static async Task<object?> Open(object? previous, bool first)
    {
        using var session = new WindowSession(new { op = "host.init", first, session = previous, prefs = WindowPreferences.Defaults });
        bool read = false, parked = false;
        object? snapshot = null;
        async Task Receive(JsonElement item)
        {
            switch (item.GetProperty("op").GetString())
            {
                case "daily.read":
                    read = true;
                    session.Send(new
                    {
                        op = "daily.snapshot",
                        data = new
                        {
                            state = "Stopped", revision = "0", phase = "None", applied = 0, stopPending = false,
                            config = new { rules = Array.Empty<object>(), proxies = Array.Empty<object>() },
                            history = Array.Empty<object>(), recordsAvailable = true
                        }
                    });
                    break;
                case "release.read":
                    session.Send(new { op = "release.read", status = "current" });
                    break;
                case "host.state":
                    session.Pending = item.GetProperty("pending").GetBoolean();
                    session.Visible = item.GetProperty("visible").GetBoolean();
                    break;
                case "host.ready":
                    session.Painted();
                    await Task.Delay(250);
                    Require(read && session.Visible && !session.Pending && session.Handle != 0, "Electron rendered a clean stopped window");
                    Require(PostMessage(session.Handle, 0x10, 0, 0), "close precisely this window");
                    break;
                case "host.park":
                    snapshot = TrayView.Capture(item.GetProperty("session"));
                    parked = true;
                    session.Close();
                    break;
                case "host.prefs":
                    break;
                default: throw new InvalidDataException("Unexpected UI command");
            }
        }
        await session.Run(Receive).WaitAsync(TimeSpan.FromSeconds(45));
        Require(parked && snapshot != null && session.Closing, "checkpoint and release after close");
        return snapshot;
    }

    static async Task Main(string[] args)
    {
        await Framing();
        if (!args.SequenceEqual(["--window"])) return;
        var folder = Directory.CreateTempSubdirectory("Winflux-window-check-");
        foreach (string key in new[] { "LOCALAPPDATA", "APPDATA" })
            Environment.SetEnvironmentVariable(key, Directory.CreateDirectory(Path.Combine(folder.FullName, key)).FullName);
        var snapshot = await Open(null, true);
        var reopened = await Open(snapshot, false);
        Require(JsonSerializer.Serialize(snapshot) == JsonSerializer.Serialize(reopened), "reopen from tray checkpoint");
        var profile = new DirectoryInfo(Path.Combine(folder.FullName, "LOCALAPPDATA", "Winflux", "Electron"));
        Require(profile.Exists && !profile.EnumerateDirectories().Any() && profile.GetFiles().All(f => f.Name == "bounds.json"),
            "no Chromium or migration profiles remain after normal close");
        folder.Delete(true);
    }
}
