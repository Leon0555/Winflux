using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Service;

// Cooperative cross-process reader/exclusive-maintenance lease on the existing protected directory.
// DELETE access is requested only to participate in share checking; no delete/rename is issued.
// Readers share DELETE, the migrator does not. Normal child I/O and directory reads still work.
// No mutex, runtime artifact, thread-affine ownership or abandoned-lock adoption is introduced.
internal static class InstallationMaintenanceLease
{
    internal static SafeFileHandle Enter(BrokerInstallation install, bool migration = false)
    {
        DriverDeviceAuthorization.AssertCurrent(true);
        BrokerInstallation.AssertProtected(install.DataDirectory, true);
        uint share = Share(migration);
        var handle = CreateFile(install.DataDirectory, 0x00010000, share, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        int error = Marshal.GetLastPInvokeError();
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new Win32Exception(error, "Installation maintenance/start lease refused.");
        }
        try
        {
            BrokerInstallation.AssertProtected(install.DataDirectory, true);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
    internal static uint Share(bool migration) => migration ? 3u : 7u;
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
