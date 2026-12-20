using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AppRoute.Contracts;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Desktop;

internal interface IExperimentalInspector
{
    IDisposable Verify(NamedPipeClientStream pipe);
    void Recheck(NamedPipeClientStream pipe, IDisposable evidence);
}
internal sealed class ExperimentalPipeTransport(IExperimentalInspector inspector, int version = 2) : IExperimentalTransport
{
    public async Task<byte[]> Exchange(byte[] request)
    {
        if (request.Length is < 1 or > ExperimentalProtocol.MaximumFrameBytes)
            throw new InvalidDataException("请求帧长度无效。");
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("无法获取当前用户身份。");
        string prefix = version switch
        {
            2 => ExperimentalProtocol.PipePrefix,
            3 => DailyRoutingProtocol.PipePrefix,
            _ => throw new InvalidOperationException("不支持的实验服务版本。")
        };
        using var pipe = new NamedPipeClientStream(".", prefix + sid, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await pipe.ConnectAsync(timeout.Token);
        return await ExchangeFramed(pipe, request, () => inspector.Verify(pipe), evidence => inspector.Recheck(pipe, evidence), timeout.Token);
    }
    internal static async Task<byte[]> ExchangeFramed(Stream stream, byte[] request, Func<IDisposable> verify, Action<IDisposable> recheck, CancellationToken token)
    {
        if (request.Length is < 1 or > ExperimentalProtocol.MaximumFrameBytes)
            throw new InvalidDataException("请求帧长度无效。");
        using var evidence = verify();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, request.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(request, token);
        await stream.FlushAsync(token);
        await stream.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > ExperimentalProtocol.MaximumFrameBytes)
            throw new InvalidDataException("响应帧长度无效。");
        byte[] response = new byte[length];
        await stream.ReadExactlyAsync(response, token);
        recheck(evidence);
        return response;
    }
}

internal sealed class WindowsBrokerInspector(int version = 2) : IExperimentalInspector
{
    const string ServiceName = "AppRoute.Experimental.Broker";
    sealed class Evidence(SafeProcessHandle process, uint pid, long creation, string image, string command) : IDisposable
    {
        public SafeProcessHandle Process = process;
        public uint Pid = pid;
        public long Creation = creation;
        public string Image = image;
        public string Command = command;
        public void Dispose() => Process.Dispose();
    }
    public IDisposable Verify(NamedPipeClientStream pipe)
    {
        var info = Scm(version);
        uint pid = PipePid(pipe);
        if (pid != info.pid || pid == 0)
            throw Fail();
        var process = OpenProcess(0x1000 | 0x00100000, false, pid);
        if (process.IsInvalid)
        {
            process.Dispose();
            throw Fail();
        }
        try
        {
            string image = ProcessImage(process);
            long creation = Creation(process);
            if (!string.Equals(image, info.image, StringComparison.OrdinalIgnoreCase) || !IsSystem(process))
                throw Fail();
            ProtectedTree(Path.GetDirectoryName(image)!);
            ProtectedPath(image, false);
            ProtectedPath(info.config, false);
            var evidence = new Evidence(process, pid, creation, image, info.command);
            Recheck(pipe, evidence);
            return evidence;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }
    public void Recheck(NamedPipeClientStream pipe, IDisposable value)
    {
        var e = (Evidence)value;
        var info = Scm(version);
        if (PipePid(pipe) != e.Pid ||
            info.pid != e.Pid || info.command != e.Command ||
            !string.Equals(info.image, e.Image, StringComparison.OrdinalIgnoreCase) || WaitForSingleObject(e.Process, 0) != 0x102 ||
            Creation(e.Process) != e.Creation ||
            !string.Equals(ProcessImage(e.Process), e.Image, StringComparison.OrdinalIgnoreCase) ||
            !IsSystem(e.Process))
            throw Fail();
        ProtectedTree(Path.GetDirectoryName(e.Image)!);
        ProtectedPath(e.Image, false);
        ProtectedPath(info.config, false);
    }
    static InvalidOperationException Fail() => new("实验服务不可用：服务身份或受保护安装证据不匹配。");
    static (uint pid, string image, string config, string command, int version) Scm(int? expectedVersion, bool requireRunning = true)
    {
        IntPtr manager = OpenSCManager(null, null, 1);
        if (manager == IntPtr.Zero)
            throw Fail();
        try
        {
            IntPtr service = OpenService(manager, ServiceName, 1 | 4);
            if (service == IntPtr.Zero)
                throw Fail();
            try
            {
                QueryServiceConfig(service, IntPtr.Zero, 0, out uint needed);
                if (needed == 0 || needed > 65536)
                    throw Fail();
                IntPtr buf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!QueryServiceConfig(service, buf, needed, out _))
                        throw Fail();
                    var cfg = Marshal.PtrToStructure<ServiceConfig>(buf);
                    if (cfg.type != 0x10 || !string.Equals(Marshal.PtrToStringUni(cfg.account), "LocalSystem", StringComparison.OrdinalIgnoreCase))
                        throw Fail();
                    string cmd = Marshal.PtrToStringUni(cfg.path) ?? throw Fail();
                    var args = Arguments(cmd);
                    if (args.Length != 3)
                        throw Fail();
                    int mode = ParseMode(args[1]);
                    if (!ModeMatches(mode, expectedVersion))
                        throw Fail();
                    string image = Canonical(args[0]);
                    string config = Canonical(args[2]);
                    if (!Environment.Is64BitProcess)
                        throw Fail();
                    string root = Canonical(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinfluxExperimental"));
                    if (!IsExpectedInstallation(root, image, config))
                        throw Fail();
                    if (!QueryServiceStatusEx(service, 0, out var status, (uint)Marshal.SizeOf<ServiceStatus>(), out _) ||
                        status.type != 0x10 ||
                        !AcceptableStatus(status.currentState, status.processId, requireRunning))
                        throw Fail();
                    return (status.processId, image, config, cmd, mode);
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }
    internal static int ReadTrustedVersion()
    {
        var info = Scm(null, false);
        ProtectedTree(Path.GetDirectoryName(info.image)!);
        ProtectedPath(info.image, false);
        ProtectedPath(info.config, false);
        return info.version;
    }
    internal static bool AcceptableStatus(uint state, uint pid, bool requireRunning) => state == 4 && pid != 0 || !requireRunning && state == 1 && pid == 0;
    internal static bool ModeMatches(int mode, int? expectedVersion) => mode is 2 or 3 && (expectedVersion is null || expectedVersion == mode);
    internal static int ParseMode(string mode) => mode switch { "--experimental-broker-service" => 2, "--daily-broker-service" => 3, _ => 0 };
    internal static bool IsExpectedInstallation(string root, string image, string config) =>
        string.Equals(image, Path.Combine(root, "AppRoute.Service.exe"), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(config, Path.Combine(root, "owner-config.json"), StringComparison.OrdinalIgnoreCase);
    internal static bool AppliesHere(PropagationFlags flags) => (flags & PropagationFlags.InheritOnly) == 0;
    internal static bool IsPrivateRuntimeDirectory(string parent, string item)
    {
        string fixedRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinfluxExperimental");
        return string.Equals(parent, fixedRoot, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item, Path.Combine(fixedRoot, "runtime"), StringComparison.OrdinalIgnoreCase);
    }
    internal static bool IsInCodeTree(string root, string path) => string.Equals(root, path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal static bool DangerousRights(FileSystemRights rights, bool inCodeTree)
    {
        const FileSystemRights replacement = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        const FileSystemRights write = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes;
        return (rights & (replacement | (inCodeTree ? write : 0))) != 0;
    }
    static string[] Arguments(string command)
    {
        IntPtr argv = CommandLineToArgvW(command, out int count);
        if (argv == IntPtr.Zero)
            throw Fail();
        try
        {
            var result = new string[count];
            for (int i = 0; i < count; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? throw Fail();
            return result;
        }
        finally
        {
            LocalFree(argv);
        }
    }
    static string Canonical(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith(@"\\?\") || path.Contains('"'))
            throw Fail();
        string full = Path.GetFullPath(path);
        if (!string.Equals(path, full, StringComparison.OrdinalIgnoreCase) || full.IndexOf(':', 2) >= 0)
            throw Fail();
        return full;
    }
    static void ProtectedTree(string root)
    {
        ProtectedPath(root, true);
        foreach (string item in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly))
        {
            var attr = File.GetAttributes(item);
            if ((attr & FileAttributes.ReparsePoint) != 0)
                throw Fail();
            if (IsPrivateRuntimeDirectory(root, item))
            {
                if ((attr & FileAttributes.Directory) == 0)
                    throw Fail();
                continue; // Broker-private data only; never a code or dependency search path.
            }
            if ((attr & FileAttributes.Directory) != 0)
                ProtectedTree(item);
            else
                ProtectedPath(item, false);
        }
    }
    static void ProtectedPath(string path, bool directory)
    {
        string full = Canonical(path);
        var current = directory ? new DirectoryInfo(full) : new FileInfo(full) as FileSystemInfo;
        string codeRoot = Canonical(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinfluxExperimental"));
        while (current != null)
        {
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw Fail();
            FileSystemSecurity security = current is DirectoryInfo d ? d.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access) : ((FileInfo)current).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            bool inCodeTree = IsInCodeTree(codeRoot, current.FullName);
            string owner = (security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value ?? throw Fail();
            if (owner != "S-1-5-18" && owner != "S-1-5-32-544" && !(!inCodeTree && owner == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"))
                throw Fail();
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                string who = ((SecurityIdentifier)rule.IdentityReference).Value;
                if (AppliesHere(rule.PropagationFlags) &&
                    rule.AccessControlType == AccessControlType.Allow && DangerousRights(rule.FileSystemRights, inCodeTree) &&
                    who != "S-1-5-18" && who != "S-1-5-32-544" &&
                    who != "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")
                    throw Fail();
            }
            current = current is DirectoryInfo dir ? dir.Parent : ((FileInfo)current).Directory;
        }
    }
    static uint PipePid(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid))
            throw Fail();
        return pid;
    }
    static string ProcessImage(SafeProcessHandle h)
    {
        var b = new StringBuilder(32768);
        int n = b.Capacity;
        if (!QueryFullProcessImageName(h, 0, b, ref n))
            throw Fail();
        return Canonical(b.ToString());
    }
    static long Creation(SafeProcessHandle h)
    {
        if (!GetProcessTimes(h, out long creation, out _, out _, out _))
            throw Fail();
        return creation;
    }
    static bool IsSystem(SafeProcessHandle h)
    {
        if (!OpenProcessToken(h, 8, out var token))
            throw Fail();
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            return identity.User?.Value == "S-1-5-18";
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ServiceConfig
    {
        public uint type, start, error;
        public IntPtr path, group;
        public uint tag;
        public IntPtr dependencies, account, display;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus
    {
        public uint type, currentState, controls, win32Exit, serviceExit, checkpoint, waitHint, processId, flags;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true)] static extern bool QueryServiceConfig(IntPtr service, IntPtr config, uint size, out uint needed);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatus status, uint size, out uint needed);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(SafePipeHandle h, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(SafeProcessHandle h, int flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(SafeProcessHandle h, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle h, uint ms);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CommandLineToArgvW(string cmd, out int count);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
}

