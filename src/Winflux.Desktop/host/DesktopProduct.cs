using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using AppRoute.Service;

// Ordinary desktop apps do not have an MSIX package identity. Require both a
// private installation subtree and signed, identical product and version data.
internal static class DesktopProduct
{
    static readonly string[] InstallRoots = [
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs")
    ];
    internal static bool Owns(string owner, string child)
    {
        var folder = Path.GetDirectoryName(owner);
        if (folder == null || !child.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase) ||
            !InstallRoots.Any(root => root.Length > 3 && folder.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) ||
            folder.Split('\\').Any(x => x.Equals("Common Files", StringComparison.OrdinalIgnoreCase) ||
                x.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase)))
            return false;
        _ = WindowsDriverApplicationIds.Resolve(owner);
        _ = WindowsDriverApplicationIds.Resolve(child);
        using var parentFile = File.OpenHandle(owner, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var childFile = File.OpenHandle(child, FileMode.Open, FileAccess.Read, FileShare.Read);
        var a = FileVersionInfo.GetVersionInfo(owner);
        var b = FileVersionInfo.GetVersionInfo(child);
        if (string.IsNullOrWhiteSpace(a.ProductName) || a.ProductName != b.ProductName ||
           string.IsNullOrWhiteSpace(a.ProductVersion) || a.ProductVersion != b.ProductVersion ||
           string.IsNullOrWhiteSpace(a.CompanyName) || a.CompanyName != b.CompanyName)
            return false;
        return Signer(owner, parentFile.DangerousGetHandle()) is { } first &&
            Signer(child, childFile.DangerousGetHandle()) is { } second && first.AsSpan().SequenceEqual(second);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfo
    {
        public uint size;
        public nint path, handle, subject;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct TrustData
    {
        public uint size;
        public nint policy, sip;
        public uint ui, revocation, choice;
        public nint file;
        public uint action;
        public nint state, url;
        public uint flags, context;
        public nint settings;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProviderCertificate
    {
        public uint size;
        public nint context;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Certificate
    {
        public uint encoding;
        public nint bytes;
        public uint length;
    }
    [DllImport("wintrust.dll", ExactSpelling = true)] static extern int WinVerifyTrust(nint hwnd, in Guid policy, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)] static extern nint WTHelperProvDataFromStateData(nint state);
    [DllImport("wintrust.dll", ExactSpelling = true)] static extern nint WTHelperGetProvSignerFromChain(nint data, uint index, int counter, uint counterIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)] static extern nint WTHelperGetProvCertFromChain(nint signer, uint index);

    // Use the leaf certificate of the signer WinVerifyTrust actually validated.
    // No prompts or URL retrieval during background discovery.
    static byte[]? Signer(string path, nint handle)
    {
        var policy = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var file = new FileInfo { size = (uint)Marshal.SizeOf<FileInfo>(), handle = handle, path = Marshal.StringToHGlobalUni(path) };
        var data = new TrustData { size = (uint)Marshal.SizeOf<TrustData>(), ui = 2, choice = 1, action = 1, flags = 0x1000 };
        try
        {
            data.file = Marshal.AllocHGlobal((int)file.size);
            Marshal.StructureToPtr(file, data.file, false);
            if (WinVerifyTrust(-1, in policy, ref data) != 0 || data.state == 0)
                return null;
            var provider = WTHelperProvDataFromStateData(data.state);
            var signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, 0, 0);
            var pointer = signer == 0 ? 0 : WTHelperGetProvCertFromChain(signer, 0);
            if (pointer == 0)
                return null;
            var leaf = Marshal.PtrToStructure<ProviderCertificate>(pointer);
            if (leaf.size < Marshal.SizeOf<ProviderCertificate>() || leaf.context == 0)
                return null;
            var certificate = Marshal.PtrToStructure<Certificate>(leaf.context);
            if (certificate.bytes == 0 || certificate.length is 0 or > 65536)
                return null;
            var bytes = new byte[certificate.length];
            Marshal.Copy(certificate.bytes, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            if (data.state != 0)
            {
                data.action = 2;
                WinVerifyTrust(-1, in policy, ref data);
            }
            Marshal.FreeHGlobal(data.file);
            Marshal.FreeHGlobal(file.path);
        }
    }
}
