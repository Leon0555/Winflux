using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

// Process relationships nominate candidates. Installation identity is verified separately.
internal static class AppProcesses
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Entry
    {
        public uint size, usage, pid;
        public UIntPtr heap;
        public uint module, threads, parent;
        public int priority;
        public uint flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string name;
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool Process32First(SafeFileHandle handle, ref Entry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32Next(SafeFileHandle handle, ref Entry entry);
    [DllImport("kernel32.dll")] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder buffer, ref int length);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle process, out long start, out long end, out long kernel, out long user);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    internal static IEnumerable<(int pid, int parent, string name)> Snapshot()
    {
        using var handle = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var entry = new Entry { size = (uint)Marshal.SizeOf<Entry>() };
        if (!Process32First(handle, ref entry))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        do
        {
            yield return ((int)entry.pid, (int)entry.parent, entry.name);
        } while (Process32Next(handle, ref entry));
    }

    internal record Item(int Pid, int Parent, long Started, string Path, bool Window);
    internal record Application(string Path, bool Background, string[] Parents, bool Independent = false);
    internal static Application[] Group(IEnumerable<Item> items)
    {
        var paths = StringComparer.OrdinalIgnoreCase;
        var byId = items.ToDictionary(p => p.Pid);
        string? Parent(Item child)
        {
            while (byId.TryGetValue(child.Parent, out var p) && p.Started < child.Started)
            {
                if (!paths.Equals(p.Path, child.Path))
                    return p.Path;
                child = p;
            }
            return null; // Unreadable or reused parent PID, or an independent launch.
        }
        return byId.Values.GroupBy(p => p.Path, paths).Select(g => new Application(
            g.Key, !g.Any(p => p.Window), g.Select(Parent).OfType<string>().Distinct(paths).ToArray(),
            g.Any(p => Parent(p) == null))).ToArray();
    }

    internal static Application[] Current() => ForRules(null);
    internal static Application[] ForRules(IEnumerable<string>? parents)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var current = Process.GetCurrentProcess();
        int session = current.SessionId;
        var items = new List<Item>();
        var buffer = new StringBuilder(32768);
        long before = DateTime.UtcNow.ToFileTimeUtc();
        var tree = Snapshot().ToDictionary(p => p.pid);
        HashSet<string>? names = null;
        if (parents != null)
        {
            var roots = parents.Select(p => Path.GetFileName(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // A bundled worker can have the same basename as the desktop executable.
            names = tree.Values.Where(p => tree.TryGetValue(p.parent, out var parent) && roots.Contains(parent.name)).Select(p => p.name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (names.Count == 0)
                return [];
            // Include all instances of a candidate to spot shared executables.
            names.UnionWith(roots);
        }
        foreach (var process in Process.GetProcesses())
        {
            using (process)
                try
                {
                    int pid = process.Id;
                    if (pid <= 0 || pid == Environment.ProcessId || !tree.TryGetValue(pid, out var entry) ||
                        (names != null && !names.Contains(entry.name)) || !entry.name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                        process.SessionId != session)
                        continue;
                    using var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
                    if (handle.IsInvalid || !GetProcessTimes(handle, out long started, out long ended, out _, out _) ||
                        started <= 0 || started > before || ended != 0 || !OpenProcessToken(handle, 8, out var token))
                        continue;
                    using (token)
                    using (var user = new WindowsIdentity(token.DangerousGetHandle()))
                        if (identity.User == null || user.User != identity.User)
                            continue;
                    int length = buffer.Capacity;
                    if (!QueryFullProcessImageName(handle, 0, buffer, ref length))
                        continue;
                    string path = buffer.ToString();
                    if (!Path.GetFileName(path).Equals(entry.name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    items.Add(new(pid, entry.parent, started, path, process.MainWindowHandle != IntPtr.Zero));
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.Security.SecurityException)
                { /* An exited or inaccessible process is not an application suggestion. */
                }
        }
        return Group(items);
    }
}
