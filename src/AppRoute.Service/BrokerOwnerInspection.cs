using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Service;

internal interface IBrokerSelfAcl : IDisposable
{
    byte[] ReadProcess();
    byte[] ReadPrimaryToken();
    void WriteProcess(byte[] descriptor);
    void WritePrimaryToken(byte[] descriptor);
}

internal static class BrokerOwnerInspection
{
    internal const int ProcessMask = 0x101000, TokenMask = 0x8;
    internal static byte[] AddReadGrant(byte[] original, string ownerSid, int mask)
    {
        if (mask is not (ProcessMask or TokenMask))
            throw new InvalidDataException("Only minimal inspection rights allowed.");
        var sid = new SecurityIdentifier(ownerSid);
        if (sid.Value != ownerSid || !(ownerSid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || ownerSid.StartsWith("S-1-12-1-", StringComparison.Ordinal)))
            throw new InvalidDataException("Fixed individual installation-owner SID required; broad principals forbidden.");
        var descriptor = new RawSecurityDescriptor(original, 0);
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 || descriptor.DiscretionaryAcl is not { } acl)
            throw new InvalidDataException("Null or absent kernel-object DACL refused.");
        int insert = 0;
        while (insert < acl.Count && (acl[insert].AceFlags & AceFlags.Inherited) == 0)
            insert++;
        acl.InsertAce(insert, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, mask, sid, false, null));
        byte[] result = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(result, 0);
        return result;
    }
    internal static void Enable(string ownerSid, IBrokerSelfAcl acl)
    {
        // Validate BOTH descriptors before writing either. Failure prevents pipe/readiness.
        byte[] process = AddReadGrant(acl.ReadProcess(), ownerSid, ProcessMask);
        byte[] token = AddReadGrant(acl.ReadPrimaryToken(), ownerSid, TokenMask);
        acl.WriteProcess(process);
        acl.WritePrimaryToken(token);
    }
}

// Only constructed for the actual trusted SCM broker itself. No PID/token/target is caller supplied.
internal sealed class WindowsBrokerSelfAcl : IBrokerSelfAcl
{
    private readonly SafeAccessTokenHandle token;
    internal WindowsBrokerSelfAcl()
    {
        DriverDeviceAuthorization.AssertCurrent(true);
        if (!OpenProcessToken(new IntPtr(-1), 0x60008, out token))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
    public byte[] ReadProcess() => Read(new IntPtr(-1));
    public byte[] ReadPrimaryToken() => Read(token.DangerousGetHandle());
    public void WriteProcess(byte[] descriptor) => Write(new IntPtr(-1), descriptor);
    public void WritePrimaryToken(byte[] descriptor) => Write(token.DangerousGetHandle(), descriptor);
    private static byte[] Read(IntPtr handle)
    {
        GetKernelObjectSecurity(handle, 4, null, 0, out uint needed);
        if (needed is < 20 or > 65536)
            throw new InvalidDataException("Object descriptor bound invalid.");
        byte[] result = new byte[(int)needed];
        if (!GetKernelObjectSecurity(handle, 4, result, (uint)result.Length, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return result;
    }
    private static void Write(IntPtr handle, byte[] descriptor)
    {
        if (!SetKernelObjectSecurity(handle, 4, descriptor))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
    public void Dispose() => token.Dispose();
    [DllImport("advapi32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetKernelObjectSecurity(IntPtr handle, uint info, [Out] byte[]? descriptor, uint length, out uint needed);
    [DllImport("advapi32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetKernelObjectSecurity(IntPtr handle, uint info, [In] byte[] descriptor);
}
