using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Service;

public sealed class DriverApplicationId
{
    public string NtPath
    {
        get;
    }
    private DriverApplicationId(string ntPath) => NtPath = ntPath;

    // Also usable by byte-fixture tests. This parser does not assert native provenance.
    public static DriverApplicationId FromNativeBlob(ReadOnlySpan<byte> blob)
    {
        if (blob.Length is < 22 or > 1024 || blob.Length % 2 != 0 || blob[^1] != 0 || blob[^2] != 0)
            throw new InvalidDataException("Invalid WFP application-ID blob size/terminator.");
        string path;
        try
        {
            path = new UnicodeEncoding(false, false, true).GetString(blob[..^2]);
        }
        catch (DecoderFallbackException e)
        {
            throw new InvalidDataException("Invalid application-ID UTF-16.", e);
        }
        if (!path.StartsWith(@"\device\", StringComparison.Ordinal) || path.Length is < 10 or > 511 ||
            path.Any(c => char.IsControl(c) || c is '/' or '*' or '?' or ':' or '"' or '<' or '>' or '|' || char.ToLowerInvariant(c) != c) ||
            path.Split('\\').Skip(1).Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException("Unsupported application-ID path.");
        return new(path);
    }
}

public static class WindowsDriverApplicationIds
{
    public static DriverApplicationId Resolve(string executablePath)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        if (string.IsNullOrWhiteSpace(executablePath) || executablePath.Length > 1024 || executablePath.Length < 3 ||
            !char.IsAsciiLetter(executablePath[0]) || executablePath[1] != ':' || executablePath[2] != '\\' ||
            executablePath[2..].Contains(':') || executablePath.Contains('/') || executablePath.Any(char.IsControl) ||
            !string.Equals(Path.GetFullPath(executablePath), executablePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A canonical local absolute executable path is required.");
        RejectReparsePath(executablePath);
        using SafeFileHandle file = File.OpenHandle(executablePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var finalPath = new StringBuilder(4096);
        uint count = GetFinalPathNameByHandle(file, finalPath, (uint)finalPath.Capacity, 2); // VOLUME_NAME_NT, normalized
        if (count == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (count >= finalPath.Capacity)
            throw new InvalidDataException("Final application path exceeds bound.");
        var dosPath = new StringBuilder(4096);
        uint dosCount = GetFinalPathNameByHandle(file, dosPath, (uint)dosPath.Capacity, 0);
        if (dosCount == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (dosCount >= dosPath.Capacity || !dosPath.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !string.Equals(dosPath.ToString()[4..], executablePath, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("DOS aliases or unresolved application paths are not supported.");
        IntPtr memory = IntPtr.Zero;
        try
        {
            uint status = FwpmGetAppIdFromFileName(executablePath, out memory);
            if (status != 0)
                throw new Win32Exception(unchecked((int)status));
            if (memory == IntPtr.Zero)
                throw new InvalidDataException("Missing WFP application ID.");
            var native = Marshal.PtrToStructure<NativeBlob>(memory);
            if (native.Size is < 22 or > 1024 || native.Data == IntPtr.Zero)
                throw new InvalidDataException("Invalid native WFP application-ID buffer.");
            byte[] blob = new byte[(int)native.Size];
            Marshal.Copy(native.Data, blob, 0, blob.Length);
            var appId = DriverApplicationId.FromNativeBlob(blob);
            // Never construct an NT path by substituting a DOS prefix. Compare independent OS results.
            if (!string.Equals(appId.NtPath, finalPath.ToString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("WFP identity does not match the opened file's normalized NT path.");
            RejectReparsePath(executablePath);
            return appId;
        }
        finally
        {
            if (memory != IntPtr.Zero)
                FwpmFreeMemory(ref memory);
        }
    }

    private static void RejectReparsePath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
            throw new ArgumentException("Executable cannot be a directory.");
        for (string? component = path; component is not null; component = Path.GetDirectoryName(component))
        {
            if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0)
                throw new NotSupportedException("Reparse application paths are not supported.");
            if (component.Split('\\').Any(p => p.EndsWith('.') || p.EndsWith(' ')))
                throw new ArgumentException("Application path aliases are not supported.");
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBlob
    {
        public uint Size;
        public IntPtr Data;
    }
    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmGetAppIdFromFileName0", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint FwpmGetAppIdFromFileName(string fileName, out IntPtr appId);
    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmFreeMemory0", ExactSpelling = true)]
    private static extern void FwpmFreeMemory(ref IntPtr memory);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint chars, uint flags);
}
