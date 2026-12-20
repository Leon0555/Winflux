using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Service;

internal static class BrokerProcessTrust
{
    internal static bool IsFixedSystemProcess(Process process, string image)
    {
        try
        {
            // Process.Start's original handle pins this process object/generation. Never reopen
            // by PID or consult MainModule/the just-created target's module list/PEB.
            var handle = process.SafeHandle;
            return IsFixedSystemProcess(image, () => QuiescenceProcessProbe.Image(handle), () =>
            {
                if (!OpenProcessToken(handle, 8, out var token))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                using (token)
                using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                    return identity.User?.Value;
            }, () => QuiescenceProcessProbe.IsRunning(handle));
        }
        catch (Exception)
        {
            return false;
        }
    }
    // Pure trust-policy seam; production callbacks all use the same retained SafeProcessHandle.
    internal static bool IsFixedSystemProcess(string image, Func<string> readImage, Func<string?> readSid, Func<bool> isRunning)
    {
        try
        {
            return isRunning() && string.Equals(readImage(), image, StringComparison.OrdinalIgnoreCase) &&
                readSid() == "S-1-5-18" && isRunning();
        }
        catch (Exception)
        {
            return false;
        }
    }
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
}
