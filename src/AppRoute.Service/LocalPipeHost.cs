using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using AppRoute.Contracts;

namespace AppRoute.Service;

public static class LocalSecurity
{
    public static void SecureDirectory(string path, string ownerSid)
    {
        var directory = Directory.CreateDirectory(path);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Data directory cannot be a reparse point.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        // Preserve the Windows-assigned owner. Restrict the DACL without asking
        // for WRITE_OWNER, which is unnecessary and unavailable in some workspaces.
        foreach (var sid in new[] { ownerSid, "S-1-5-18" })
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        directory.SetAccessControl(security);
        foreach (string name in new[] { "workspace.db", "workspace.db-journal", "workspace.db-wal", "workspace.db-shm" })
        {
            var file = new FileInfo(Path.Combine(path, name));
            if (!file.Exists)
                continue;
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Database cannot be a reparse point.");
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { ownerSid, "S-1-5-18" })
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.FullControl, AccessControlType.Allow));
            file.SetAccessControl(acl);
        }
    }
}

public sealed class LocalPipeHost(ControlService service, string ownerSid)
{
    public string PipeName => $"AppRoute.Control.v1.{ownerSid}";
    public async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var pipe = CreatePipe();
            await pipe.WaitForConnectionAsync(token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                // Read first: impersonation must use the security context of a client that has written to this pipe.
                byte[] bytes = await WireProtocol.ReadFrameAsync(pipe, deadline.Token);
                string? caller = null;
                pipe.RunAsClient(() =>
                {
                    using var identity = WindowsIdentity.GetCurrent(true);
                    caller = identity?.User?.Value;
                });
                var response = service.Handle(bytes, caller ?? "");
                await WireProtocol.WriteFrameAsync(pipe, response, deadline.Token);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or OperationCanceledException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { /* Invalid/truncated frames and abandoned clients close without echoing untrusted IDs. */
            }
        }
    }

    private NamedPipeServerStream CreatePipe()
        => CreateRestrictedPipe(PipeName, ownerSid);

    internal static string RestrictedPipeSddl(string ownerSid) => $"D:P(A;;GA;;;{ownerSid})(A;;GA;;;SY)";
    internal static NamedPipeServerStream CreateRestrictedPipe(string pipeName, string ownerSid)
    {
        string sddl = RestrictedPipeSddl(ownerSid);
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new System.ComponentModel.Win32Exception();
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            // Overlapped duplex; first-instance protection; byte mode; remote clients rejected in kernel.
            var handle = CreateNamedPipe($@"\\.\pipe\{pipeName}", 0x40000003 | 0x00080000, 0x00000008, 1, 4096, 4096, 0, ref attributes);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                throw new System.ComponentModel.Win32Exception();
            }
            try
            {
                return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        finally
        {
            LocalFree(descriptor);
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }
    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(
        string name,
        uint openMode,
        uint pipeMode,
        uint instances,
        uint outBuffer,
        uint inBuffer,
        uint timeout,
        ref SecurityAttributes attributes);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
