using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;

namespace AppRoute.Service;

public sealed record DriverTransportResult(bool Success, int Win32Error, byte[] Output, uint BytesReturned);
public interface IExperimentalDriverTransport : IDisposable
{
    DriverTransportResult Exchange(byte[] request);
}

public static class DriverDeviceAuthorization
{
    // Pure gate for independent tests; the real adapter obtains these values from OS tokens itself.
    public static void Validate(bool explicitlyEnabled, string? processSid, bool threadIsImpersonating)
    {
        if (!explicitlyEnabled)
            throw new InvalidOperationException("Experimental driver access is disabled.");
        if (threadIsImpersonating || processSid != "S-1-5-18")
            throw new UnauthorizedAccessException("Requires the actual LocalSystem process identity without thread impersonation.");
    }
    internal static void AssertCurrent(bool enabled)
    {
        if (!enabled)
        {
            Validate(false, null, false);
            return;
        }
        using var thread = WindowsIdentity.GetCurrent(true);
        using var process = WindowsIdentity.GetCurrent(false);
        Validate(true, process?.User?.Value, thread is not null);
    }
}

// Synchronous by design: no advertised cancellation/deadline for an in-flight kernel call.
// Only explicit protected worker/isolated-test paths open this adapter; GUI code cannot reuse it.
public sealed class WindowsExperimentalDriverDevice : IExperimentalDriverTransport
{
    private readonly SafeFileHandle handle;
    private readonly object sync = new();
    private bool disposed;
    private readonly bool daily;
    private readonly SafeFileHandle? maintenance;
    private WindowsExperimentalDriverDevice(SafeFileHandle value, bool daily = false, SafeFileHandle? maintenance = null)
    {
        handle = value;
        this.daily = daily;
        this.maintenance = maintenance;
    }

    public static WindowsExperimentalDriverDevice OpenForIsolatedTesting(bool explicitlyEnabled = false)
        => Open(explicitlyEnabled, false);
    internal static WindowsExperimentalDriverDevice OpenDaily(bool explicitlyEnabled = false) => Open(explicitlyEnabled, true);
    private static WindowsExperimentalDriverDevice Open(bool explicitlyEnabled, bool daily)
    {
        DriverDeviceAuthorization.AssertCurrent(explicitlyEnabled);
        SafeFileHandle? maintenance = null;
        if (string.Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\'), BrokerInstallation.ExpectedRoot, StringComparison.OrdinalIgnoreCase))
            maintenance = InstallationMaintenanceLease.Enter(BrokerInstallation.LoadCurrent(readOnlyExistingRuntime: true));
        SafeFileHandle handle = CreateFile(@"\\.\AppRoute", 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        int error = Marshal.GetLastPInvokeError();
        if (handle.IsInvalid)
        {
            handle.Dispose();
            maintenance?.Dispose();
            throw new Win32Exception(error);
        }
        return new(handle, daily, maintenance);
    }

    public DriverTransportResult Exchange(byte[] request)
    {
        ArgumentNullException.ThrowIfNull(request);
        int replyBytes = ValidatePairing(request, daily);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            DriverDeviceAuthorization.AssertCurrent(true); // An impersonating UI thread cannot reuse this handle.
            byte[] output = new byte[replyBytes];
            bool success = DeviceIoControl(handle, ExperimentalDriverWire.Ioctl, request, (uint)request.Length,
                output, (uint)output.Length, out uint returned, IntPtr.Zero);
            int error = success ? 0 : Marshal.GetLastPInvokeError();
            return new(success, error, output, returned);
        }
    }
    internal static int ValidatePairing(byte[] request, bool daily)
    {
        if (request.Length < 48)
            throw new ArgumentException("Invalid IOCTL header.");
        uint command = BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(12));
        int expected = command == (uint)DriverCommand.Stage ? (daily ? DailyDriverWire.StageBytes : ExperimentalDriverWire.StageBytes) : 48;
        if (!Enum.IsDefined((DriverCommand)command) || request.Length != expected || BinaryPrimitives.ReadUInt32LittleEndian(request) != 0x31525241 ||
            BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(4)) != 1 || BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(6)) != (daily ? 2 : 1) ||
            BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(8)) != expected)
            throw new ArgumentException("Exact selected native ABI pairing required.");
        return daily ? DailyDriverWire.ReplyBytes : ExperimentalDriverWire.ReplyBytes;
    }
    public void Dispose()
    {
        lock (sync)
        {
            if (!disposed)
            {
                disposed = true;
                handle.Dispose();
                maintenance?.Dispose();
            }
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, [In] byte[] input, uint inputBytes,
        [Out] byte[] output, uint outputBytes, out uint returned, IntPtr overlapped);
}
