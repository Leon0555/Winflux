using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using AppRoute.Contracts;
using AppRoute.Service;

internal sealed record AppPathChange(string id, string from, string to);
internal sealed record AppPathPlan(AppPathChange[] updates, AppPathChange[] suggestions, string[] missing)
{
    internal DailyConfiguration Replace(DailyConfiguration config) => config with
    {
        Rules = config.Rules.Select(rule => updates.FirstOrDefault(x => x.id == rule.Id.ToString() && x.from == rule.Executable) is { } move
            ? rule with
            {
                Executable = move.to
            } : rule).ToArray()
    };
}

// Only a registration belonging to this desktop user can authorize an automatic move.
// Resolve paths locally, never run a candidate, a shortcut, or a package-provided command.
internal sealed class AppPathUpdates(Func<string, IReadOnlyList<string>>? registrations = null,
    Func<string, bool>? usable = null, Func<string, bool>? exists = null, Func<AppProcesses.Application[]>? running = null,
    Func<string, IReadOnlyList<string>>? entries = null)
{
    readonly Func<string, IReadOnlyList<string>> applications = entries ?? ApplicationEntries;
    static readonly StringComparer Equal = StringComparer.OrdinalIgnoreCase;
    const StringComparison Ignore = StringComparison.OrdinalIgnoreCase;
    static readonly string Store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
    sealed record Package(string Parent, string Family, string Arch, Version Version, string Relative);
    readonly Func<string, IReadOnlyList<string>> lookup = registrations ?? RegisteredRoots;
    readonly Func<string, bool> present = exists ?? File.Exists;

    static bool Local(string path) =>
        path.Length is > 3 and <= 1024 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
        !path[2..].Contains(':') && !path.Contains('/') && !path.Any(char.IsControl) &&
        !path[3..].Split('\\').Any(part => part.Length == 0 || part.EndsWith(' ') || part.EndsWith('.')) &&
        Equal.Equals(path, Path.GetFullPath(path)) && new DriveInfo(path[..3]).DriveType == DriveType.Fixed;

    static Package? Identify(string path, bool directory = false)
    {
        string parent = Store;
        if (!path.StartsWith(parent + "\\", Ignore))
        {
            parent = path[..3] + "WindowsApps";
            if (!path.StartsWith(parent + "\\", Ignore))
                return null;
        }
        var split = path.IndexOf('\\', parent.Length + 1);
        if (directory != (split < 0))
            return null;
        if (directory)
            split = path.Length;
        var full = path[(parent.Length + 1)..split];
        var parts = full.Split('_');
        if (parts.Length != 5 || parts[3].Length != 0 || parts[2] is not ("x64" or "x86" or "neutral") ||
            !Version.TryParse(parts[1], out var version) || version.Revision < 0)
            return null;
        var family = new StringBuilder(128);
        uint size = (uint)family.Capacity;
        if (PackageFamilyNameFromFullName(full, ref size, family) != 0)
            return null;
        return new(parent, family.ToString(), parts[2], version, directory ? "" : path[(split + 1)..]);
    }

    bool Usable(string path)
    {
        try
        {
            if (!Local(path) || !path.EndsWith(".exe", Ignore))
                return false;
            if (usable != null)
                return usable(path);
            _ = WindowsDriverApplicationIds.Resolve(path);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Used for comparison only, never as input to a filesystem operation.
    internal static DailyHelperExclusion Exclusion(DailyRule parent, string path) =>
        new(parent.Id, Path.GetRelativePath(Path.GetDirectoryName(parent.Executable)!, path).ToUpperInvariant());

    // Two separate applications can be installed by the same package. Its
    // launchable entries must not become helpers, even during a headless launch.
    static IReadOnlyList<string> ApplicationEntries(string root)
    {
        using var reader = XmlReader.Create(Path.Combine(root, "AppxManifest.xml"), new XmlReaderSettings
        {
            XmlResolver = null,
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 4 * 1024 * 1024
        });
        var document = XDocument.Load(reader);
        return document.Descendants().Where(e => e.Name.LocalName == "Application" && e.Parent?.Name.LocalName == "Applications")
            .Select(e => e.Attribute("Executable")?.Value?.Replace('/', '\\') ?? "").Where(p => p.Length > 0).ToArray();
    }

    // The process tree suggests candidates only. Require independent installation
    // evidence before adding an exact path to the existing routing table.
    internal DailyConfiguration WithHelpers(DailyConfiguration config, DailyConfiguration? proposed = null)
    {
        if (config.Rules.Count >= DailyRoutingProtocol.MaxRules)
            return config;
        var parents = config.Rules.Where(r => r.Enabled).GroupBy(r => r.Executable, Equal)
            .Where(g => g.Count() == 1 && g.First().Action != ExperimentalAction.Direct)
            .ToDictionary(g => g.Key, g => g.First(), Equal);
        if (parents.Count == 0)
            return config;
        var reserved = config.Rules.Select(r => r.Executable).ToHashSet(Equal);
        var rules = config.Rules.ToList();
        AppProcesses.Application[] apps;
        try
        {
            apps = running?.Invoke() ?? AppProcesses.ForRules(parents.Keys);
        }
        catch (Exception)
        {
            return config;
        }
        foreach (var app in apps.OrderBy(a => a.Path, Equal))
        {
            if (!app.Background || app.Independent || app.Parents.Length != 1 || !parents.TryGetValue(app.Parents[0], out var parent) ||
                !reserved.Add(app.Path))
                continue;
            try
            {
                if (!Local(parent.Executable) || !Local(app.Path))
                    continue;
                var main = parent.FollowRuleId is Guid owner ? config.Rules.Single(r => r.Id == owner) : parent;
                if (config.ExcludedHelpers?.Contains(Exclusion(main, app.Path)) == true)
                    continue;
                var package = Identify(parent.Executable);
                if (package == null)
                {
                    if (!DesktopProduct.Owns(main.Executable, app.Path))
                        continue;
                }
                else
                {
                    if (Identify(app.Path) is not { } child || !Equal.Equals(package.Family, child.Family) ||
                        child.Version != package.Version || child.Arch != package.Arch)
                        continue;
                    var roots = lookup(package.Family);
                    if (roots.Count != 1 || !Equal.Equals(Path.Combine(roots[0], child.Relative), app.Path) ||
                        !Equal.Equals(Path.Combine(roots[0], package.Relative), parent.Executable) || !Usable(app.Path))
                        continue;
                    var launches = applications(roots[0]);
                    if (launches.Count == 0 || launches.Any(p => Equal.Equals(Path.GetFullPath(p, roots[0]), app.Path)))
                        continue;
                }
                var id = proposed?.Rules.FirstOrDefault(r => Equal.Equals(r.Executable, app.Path))?.Id ?? Guid.NewGuid();
                rules.Add(parent with
                {
                    Id = id,
                    Executable = app.Path,
                    FollowRuleId = main.Id
                });
                if (rules.Count == DailyRoutingProtocol.MaxRules)
                    break;
            }
            catch (Exception) { /* A disappearing process is never an instruction to add a rule. */ }
        }
        return rules.Count == config.Rules.Count ? config : config with
        {
            Rules = rules.ToArray()
        };
    }

    internal AppPathPlan Scan(DailyConfiguration? config, bool preview = true)
    {
        if (config == null || !OperatingSystem.IsWindows())
            return new([], [], []);
        var packages = new List<(DailyRule Rule, Package Identity)>();
        var missing = new HashSet<string>();
        var updates = new List<AppPathChange>();
        var suggestions = new List<AppPathChange>();
        var reserved = config.Rules.Select(r => r.Executable).ToHashSet(Equal);
        foreach (var rule in config.Rules)
        {
            var path = rule.Executable;
            try
            {
                if (!Local(path) || !path.EndsWith(".exe", Ignore))
                    continue;
                var pkg = Identify(path);
                if (pkg != null)
                    packages.Add((rule, pkg));
                if (!preview || present(path))
                    continue;
                missing.Add(rule.Id.ToString());
                if (pkg == null && !path.Split('\\').Contains("WindowsApps", Equal) &&
                   Suggest(path) is { } to && !reserved.Contains(to))
                    suggestions.Add(new(rule.Id.ToString(), path, to));
            }
            catch (Exception) { /* An unreadable directory cannot supply a candidate. */ }
        }
        foreach (var group in packages.GroupBy(x => x.Identity.Family, Equal))
        {
            try
            {
                var roots = lookup(group.Key);
                if (roots.Count != 1 || !Local(roots[0]))
                    continue;
                var root = roots[0];
                var next = Identify(root, directory: true);
                if (next == null || !Equal.Equals(group.Key, next.Family) ||
                    group.Any(x => !Equal.Equals(next.Parent, x.Identity.Parent) || next.Arch != x.Identity.Arch ||
                        next.Version < x.Identity.Version))
                    continue;
                var moves = group.Where(x => next.Version > x.Identity.Version)
                    .Select(x => new AppPathChange(x.Rule.Id.ToString(), x.Rule.Executable, Path.Combine(root, x.Identity.Relative))).ToArray();
                // Same relative path for every helper. Never guess an executable by basename.
                // A disabled rule stays disabled, and may be repaired separately if its helper was removed.
                var valid = moves.Where(m => !reserved.Contains(m.to) && Usable(m.to)).ToArray();
                if (moves.Select(m => m.to).Distinct(Equal).Count() != moves.Length ||
                   group.Any(x => x.Rule.Enabled && next.Version > x.Identity.Version && !valid.Any(m => m.id == x.Rule.Id.ToString())))
                {
                    foreach (var m in moves)
                        missing.Add(m.id);
                    continue;
                }
                foreach (var m in valid)
                {
                    updates.Add(m);
                    missing.Remove(m.id);
                }
            }
            catch (Exception) { /* Registration may change during a Store update. Try again on the next read. */ }
        }
        var unique = suggestions.GroupBy(x => x.to, Equal).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
        return new([.. updates], unique, [.. missing]);
    }

    // Conventional desktop updaters have no trusted package identity. Offer only a unique
    // sibling with the same layout. No recursive searches and no automatic writes.
    string? Suggest(string path)
    {
        for (var dir = Path.GetDirectoryName(path); dir != null; dir = Path.GetDirectoryName(dir))
        {
            var name = Path.GetFileName(dir);
            var prefix = name.StartsWith("app-", Ignore) ? "app-" : name.StartsWith("v", Ignore) ? "v" : "";
            if (!Number(name[prefix.Length..], out var old))
                continue;
            var parent = Path.GetDirectoryName(dir);
            if (parent == null || parent.Length <= 3)
                return null;
            for (var p = parent; p != null; p = Path.GetDirectoryName(p))
                if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                    return null;
            string? candidate = null;
            int count = 0;
            foreach (var folder in Directory.EnumerateDirectories(parent))
            {
                if (++count > 128)
                    return null;
                var sibling = Path.GetFileName(folder);
                if (!sibling.StartsWith(prefix, Ignore) || !Number(sibling[prefix.Length..], out var newer) || newer <= old)
                    continue;
                var target = Path.Combine(folder, path[(dir.Length + 1)..]);
                if (!Usable(target))
                    continue;
                if (candidate != null)
                    return null;
                candidate = target;
            }
            return candidate;
        }
        return null;
        static bool Number(string value, out Version? number)
        {
            number = null;
            return value.All(c => char.IsAsciiDigit(c) || c == '.') && Version.TryParse(value, out number);
        }
    }

    // GetPackagesByPackageFamily uses the current user's registration, not all staged
    // versions on disk. Keep the native pointer table and string buffer alive together.
    static IReadOnlyList<string> RegisteredRoots(string family)
    {
        uint count = 0, chars = 0;
        if (GetPackagesByPackageFamily(family, ref count, 0, ref chars, 0) != 122 ||
            count is 0 or > 256 || chars is 0 or > 131072)
            return [];
        int bytes = checked((int)count * IntPtr.Size);
        nint memory = Marshal.AllocHGlobal(checked(bytes + (int)chars * 2));
        try
        {
            if (GetPackagesByPackageFamily(family, ref count, memory, ref chars, memory + bytes) != 0)
                return [];
            var roots = new List<string>();
            for (int i = 0; i < count; i++)
            {
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory, i * IntPtr.Size));
                if (string.IsNullOrEmpty(name))
                    return [];
                var parts = name.Split('_');
                if (parts.Length != 5 || parts[3].Length != 0)
                    continue; // Exclude resource packs and bundles.
                var path = new StringBuilder(1025);
                uint size = (uint)path.Capacity;
                if (GetPackagePathByFullName(name, ref size, path) != 0 ||
                   !Equal.Equals(name, Path.GetFileName(path.ToString())))
                    return [];
                roots.Add(path.ToString());
            }
            return roots;
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetPackagesByPackageFamily(string family, ref uint count, nint names, ref uint chars, nint buffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetPackagePathByFullName(string name, ref uint size, StringBuilder path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int PackageFamilyNameFromFullName(string fullName, ref uint size, StringBuilder family);
}
