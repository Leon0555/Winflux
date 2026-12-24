using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;
using Microsoft.Win32;

internal sealed partial class Program
{
    record EntryInfo(string path, string name, bool running, string? icon, bool background = false, string[]? parents = null);
    sealed record Request(string op, string[]? paths = null);
    bool picking;

    // The only links the desktop can open are constructed by the host.
    // Files from the picker/drop are metadata sources, never launch targets.
    async Task CatalogRequest(WindowSession core, Request msg)
    {
        string op = msg.op;
        void Reply(object value)
        {
            if (Current(core)) core.Send(value);
        }
        try
        {
            string[] paths = [];
            switch (op)
            {
                case "github":
                    Process.Start(new ProcessStartInfo(ReleaseCheck.Repository) { UseShellExecute = true });
                    return;
                case "release.read":
                case "release.check":
                    var update=await updates.Check(manual:op=="release.check");
                    if(!exiting)Reply(new {op,status=update.Status,version=update.Target?.Label});
                    return;
                case "release.open":
                    if(!exiting && updates.AvailablePage is { } page)
                        Process.Start(new ProcessStartInfo(page){UseShellExecute=true});
                    return;
                case "browse":
                    if (picking)
                        return;
                    picking = true;
                    try
                    {
                        await Task.Yield();
                        if (!Current(core))
                            return;
                        using var dlg = new Forms.OpenFileDialog
                        {
                            Title = "选择应用",
                            Multiselect = true,
                            Filter = "应用和快捷方式 (*.exe;*.lnk)|*.exe;*.lnk",
                            DereferenceLinks = false,
                            CheckFileExists = true
                        };
                        if (dlg.ShowDialog(core) != Forms.DialogResult.OK)
                        {
                            Reply(new
                            {
                                op,
                                cancel = true
                            });
                            return;
                        }
                        paths = dlg.FileNames;
                    }
                    finally
                    {
                        picking = false;
                    }
                    break;
                case "drop":
                case "restore":
                    paths = msg.paths ?? [];
                    break;
                case "catalog":
                    break;
                default:
                    return;
            }
            if (paths.Length > 512)
            {
                Reply(new
                {
                    op,
                    error = "每次最多选择 512 个文件。"
                });
                return;
            }
            var entries = await Task.Run(() => ReadApps(op, paths));
            var unresolved = op == "restore" ? paths.Except(entries.Select(x => x.path), StringComparer.OrdinalIgnoreCase).ToArray() : null;
            Reply(new
            {
                op,
                rows = entries,
                unresolved,
                skipped = Math.Max(0, paths.Length - entries.Count)
            });
        }
        catch (Exception)
        {
            if (!Current(core) || op == "release.read")
                return;
            if (op == "release.check")
                Reply(new
                {
                    op,
                    status = "unavailable"
                });
            else
                Reply(new
                {
                    op,
                    error = op is "github" or "release.open" ? "无法打开浏览器。" : "读取失败，请重新选择本机应用。"
                });
        }
    }
    static bool Local(string file)
    {
        if (file.Length < 4 || !char.IsAsciiLetter(file[0]) || file[1] != ':' || file[2] != '\\' || file.IndexOf(':', 2) >= 0)
            return false;
        return new DriveInfo(file[..3]).DriveType == DriveType.Fixed;
    }
    static string? AppImage(string path)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon == null)
                return null;
            using var bitmap = icon.ToBitmap();
            using var bytes = new MemoryStream();
            bitmap.Save(bytes, System.Drawing.Imaging.ImageFormat.Png);
            return "data:image/png;base64," + Convert.ToBase64String(bytes.ToArray());
        }
        catch
        {
            return null;
        }
    }
    static List<EntryInfo> ReadApps(string op, string[] files)
    {
        var found = new Dictionary<string, EntryInfo>(StringComparer.OrdinalIgnoreCase);
        int iconBudget = 4 * 1024 * 1024;
        dynamic? shell = null;
        void Add(string? file, string? label = null, AppProcesses.Application? active = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(file) || !Local(file))
                    return;
                if (file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    if (!File.Exists(file))
                        return;
                    shell ??= Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!);
                    dynamic link = shell!.CreateShortcut(file);
                    try
                    {
                        file = (string)link.TargetPath;
                    }
                    finally
                    {
                        Marshal.FinalReleaseComObject(link);
                    }
                    if (!Local(file))
                        return;
                }
                if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return;
                var path = Path.GetFullPath(file);
                var stem = Path.GetFileNameWithoutExtension(path);
                if (op == "catalog" && (stem.StartsWith("unins", StringComparison.OrdinalIgnoreCase) || stem.Equals("update", StringComparison.OrdinalIgnoreCase)))
                    return;
                if (found.TryGetValue(path, out var existing))
                {
                    if (active != null)
                        found[path] = existing with
                        {
                            running = true,
                            background = active.Background,
                            parents = active.Parents
                        };
                    return;
                }
                if (!File.Exists(path))
                    return;
                var name = string.IsNullOrWhiteSpace(label) ? FileVersionInfo.GetVersionInfo(path).FileDescription : label;
                var icon = iconBudget > 0 ? AppImage(path) : null;
                iconBudget -= icon?.Length ?? 0;
                found[path] = new(
                    path,
                    string.IsNullOrWhiteSpace(name) ? stem : name.Trim(),
                    active != null,
                    iconBudget >= 0 ? icon : null,
                    active?.Background ?? false,
                    active?.Parents);
            }
            catch (Exception) { /* Invalid shortcut or inaccessible application. */ }
        }
        try
        {
            if (op == "catalog")
            {
                foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
                {
                    var root = Environment.GetFolderPath(folder);
                    if (!Local(root) || !Directory.Exists(root))
                        continue;
                    foreach (var shortcut in Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    }))
                        Add(shortcut, Path.GetFileNameWithoutExtension(shortcut));
                }
                foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                    foreach (var sub in new[]
                    {
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
                    })
                    {
                        using var all = hive.OpenSubKey(sub);
                        if (all == null)
                            continue;
                        foreach (var child in all.GetSubKeyNames())
                        {
                            try
                            {
                                using var key = all.OpenSubKey(child);
                                if (key?.GetValue("DisplayIcon") is not string path)
                                    continue;
                                var end = path.LastIndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                                if (end > 0)
                                    Add(path[..(end + 4)].TrimStart('"'), key.GetValue("DisplayName") as string);
                            }
                            catch { }
                        }
                    }
                try
                {
                    var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + Path.DirectorySeparatorChar;
                    foreach (var app in AppProcesses.Current())
                    {
                        if (app.Background && app.Path.StartsWith(windows, StringComparison.OrdinalIgnoreCase) && !found.ContainsKey(app.Path))
                            continue;
                        Add(app.Path, active: app);
                    }
                }
                catch (System.ComponentModel.Win32Exception) { /* Keep registered apps and manual selection available. */ }
            }
            else
                foreach (var file in files)
                    Add(file);
        }
        finally
        {
            if (shell != null)
                Marshal.FinalReleaseComObject(shell);
        }
        return found.Values.OrderBy(x => x.background).ThenBy(x => x.name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}
