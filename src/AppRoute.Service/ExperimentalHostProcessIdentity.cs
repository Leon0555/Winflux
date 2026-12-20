using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AppRoute.Service;

public sealed record ExperimentalHostProcessIdentity(uint ProcessId, ulong CreationFileTime)
{
    public static ExperimentalHostProcessIdentity ReadCurrent()
    {
        if (!GetProcessTimes(new IntPtr(-1), out var created, out _, out _, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new(checked((uint)Environment.ProcessId), ((ulong)created.High << 32) | created.Low);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
    }
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessTimes(IntPtr process, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);
}
