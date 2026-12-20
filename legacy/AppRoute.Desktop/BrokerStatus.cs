using System.Runtime.InteropServices;

namespace AppRoute.Desktop;
internal enum BrokerAvailability { Running, NotInstalled, Stopped, Other }
internal static class BrokerStatus
{
    internal static BrokerAvailability Query()
    {
        IntPtr manager = OpenSCManager(null, null, 1);
        if (manager == IntPtr.Zero) return BrokerAvailability.Other;
        try
        {
            IntPtr service = OpenService(manager, "AppRoute.Experimental.Broker", 4);
            if (service == IntPtr.Zero) return Marshal.GetLastWin32Error() == 1060 ? BrokerAvailability.NotInstalled : BrokerAvailability.Other;
            try
            {
                if (!QueryServiceStatusEx(service, 0, out var status, (uint)Marshal.SizeOf<ServiceStatus>(), out _)) return BrokerAvailability.Other;
                return status.currentState switch { 1 => BrokerAvailability.Stopped, 4 => BrokerAvailability.Running, _ => BrokerAvailability.Other };
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }
    [StructLayout(LayoutKind.Sequential)] struct ServiceStatus { public uint type, currentState, controls, win32Exit, serviceExit, checkpoint, waitHint, processId, flags; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatus status, uint size, out uint needed);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr service);
}
