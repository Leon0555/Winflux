using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Service;

internal static class BrokerWindowsServices
{
    internal sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Status
    {
        public uint Type, State, Accepted, Win32Exit, SpecificExit, Checkpoint, WaitHint, ProcessId, Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Config
    {
        public uint Type, Start, Error;
        public IntPtr Binary, Group;
        public uint Tag;
        public IntPtr Dependencies, Account, Display;
    }
    internal static Handle Open(string service, uint rights)
    {
        using var scm = OpenSCManager(null, null, 1);
        if (scm.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var result = OpenService(scm, service, rights);
        if (result.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            result.Dispose();
            throw new Win32Exception(error);
        }
        return result;
    }
    // Only these two fixed names; absence must come from OpenService, never an SCM-open failure.
    internal static (int Broker, int Driver) ObserveFixedServiceAbsence(Func<string, int>? openError = null, QuiescenceTrace? trace = null)
    {
        openError ??= ReadServiceOpenError;
        int broker = QuiescenceTrace.Call(trace, QuiescencePhase.ScmBrokerOpen, () => openError(BrokerInstallation.ServiceName));
        int driver = QuiescenceTrace.Call(trace, QuiescencePhase.ScmDriverOpen, () => openError("AppRoute"));
        if (broker != 1060 || driver != 1060)
            throw new InvalidDataException("Both fixed services must return ERROR_SERVICE_DOES_NOT_EXIST from OpenService.");
        return (broker, driver);
    }
    private static int ReadServiceOpenError(string name)
    {
        using var scm = OpenSCManager(null, null, 1);
        if (scm.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        using var service = OpenService(scm, name, 1 | 4);
        return service.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }
    internal static Status Query(Handle service)
    {
        if (!QueryServiceStatusEx(service, 0, out var status, (uint)Marshal.SizeOf<Status>(), out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return status;
    }
    internal static void VerifyConfig(Handle service, uint type, string image, string? account = null, uint expectedStartType = 3, bool attributedBroker = false)
    {
        if (expectedStartType is not (3 or 4))
            throw new InvalidDataException("Only exact demand/disabled start observations are supported.");
        const int size = 8192;
        IntPtr memory = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryServiceConfig(service, memory, size, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var config = Marshal.PtrToStructure<Config>(memory);
            string actual = Text(config.Binary, memory, size);
            ValidateConfiguration(
                config.Type,
                config.Start,
                actual,
                account is null ? null : Text(config.Account, memory, size),
                type,
                image,
                account,
                expectedStartType,
                attributedBroker);
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }
    internal static void ValidateConfiguration(uint actualType, uint actualStart, string actualImage, string? actualAccount,
        uint expectedType, string expectedImage, string? expectedAccount = null, uint expectedStartType = 3, bool attributedBroker = false)
    {
        if (expectedStartType is not (3 or 4))
            throw new InvalidDataException("Only exact demand/disabled start observations are supported.");
        if (attributedBroker && (expectedType != 16 || expectedAccount != "LocalSystem" || expectedStartType != 3))
            throw new InvalidDataException("Automatic admission is only for the attributed SYSTEM broker startup.");
        if (expectedType == 1 && actualImage.StartsWith(@"\??\", StringComparison.Ordinal))
            actualImage = actualImage[4..];
        if (actualType != expectedType || !(actualStart == expectedStartType || attributedBroker && actualStart == 2) || !string.Equals(actualImage, expectedImage, StringComparison.OrdinalIgnoreCase) ||
            expectedAccount is not null && actualAccount != expectedAccount)
            throw new InvalidDataException("Fixed SCM object configuration mismatch.");
    }
    private static string Text(IntPtr pointer, IntPtr buffer, int bytes)
    {
        if (pointer == IntPtr.Zero)
            return "";
        long offset = pointer.ToInt64() - buffer.ToInt64();
        if (offset < 0 || offset >= bytes || offset % 2 != 0)
            throw new InvalidDataException("SCM config pointer outside bounded buffer.");
        var text = new System.Text.StringBuilder();
        for (int at = (int)offset; at + 1 < bytes; at += 2)
        {
            char c = (char)Marshal.ReadInt16(buffer, at);
            if (c == 0)
                return text.ToString();
            text.Append(c);
        }
        throw new InvalidDataException("Unterminated SCM config string.");
    }
    internal static async Task WaitState(Handle service, uint desired, Action<uint>? diagnostic = null)
    {
        while (true)
        {
            var current = Query(service);
            try
            {
                diagnostic?.Invoke(current.State);
            }
            catch { }
            if (current.State == desired)
                return;
            if (current.State is not (2 or 3))
                throw new IOException("Unexpected SCM transition; outcome not adopted.");
            await Task.Delay(100); // Caller retains this original task on observation timeout.
        }
    }
    internal static void Start(Handle service)
    {
        if (!StartService(service, 0, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
    internal static void Stop(Handle service)
    {
        if (!ControlService(service, 1, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern Handle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern Handle OpenService(Handle manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseServiceHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryServiceStatusEx(Handle service, uint level, out Status status, uint bytes, out uint needed);
    [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryServiceConfig(Handle service, IntPtr config, int bytes, out uint needed);
    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool StartService(Handle service, uint count, IntPtr args);
    [DllImport("advapi32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool ControlService(Handle service, uint control, out Status status);
}

internal sealed partial class WindowsBrokerRuntime(BrokerInstallation installation) : IBrokerRuntime
{
    private bool owned;
    internal DailyStopTrace? StopDiagnostics
    {
        get; set;
    }
    public Task<bool> HasUnknownExistingObjectsAsync() => Task.Run(() =>
    {
        using var driver = BrokerWindowsServices.Open("AppRoute", 1 | 4);
        BrokerWindowsServices.VerifyConfig(driver, 1, installation.DriverImage);
        bool workerPresent = Mutex.TryOpenExisting(installation.WorkerMutex, out var worker);
        worker?.Dispose();
        return workerPresent || Directory.EnumerateFiles(installation.DataDirectory, "run-*.json").Any() || BrokerWindowsServices.Query(driver).State != 1;
    });
    public async Task LoadFreshDriverAsync()
    {
        DriverDeviceAuthorization.AssertCurrent(true);
        using var driver = BrokerWindowsServices.Open("AppRoute", 1 | 4 | 16);
        BrokerWindowsServices.VerifyConfig(driver, 1, installation.DriverImage);
        Mutex? existing = null;
        if (owned ||
            BrokerWindowsServices.Query(driver).State != 1 ||
            Directory.EnumerateFiles(installation.DataDirectory, "run-*.json").Any() ||
            Mutex.TryOpenExisting(installation.WorkerMutex, out existing))
        {
            existing?.Dispose();
            throw new IOException("Existing driver/worker cannot be adopted.");
        }
        BrokerWindowsServices.Start(driver);
        owned = true;
        await BrokerWindowsServices.WaitState(driver, 4);
    }
    public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start, Action<BrokerWorkerObservation> observe, CancellationToken beforeLaunch) => ManagedBrokerWorker.Launch(installation, start, observe, beforeLaunch);
    public async Task UnloadOwnedDriverAsync()
    {
        StopDiagnostics?.Record(DailyStopPhase.DriverOwnership, owned ? DailyStopResult.Yes : DailyStopResult.No);
        if (!owned)
            throw new IOException("No owned driver session.");
        using var driver = DailyStopTrace.Call(StopDiagnostics, DailyStopPhase.DriverConfig, () => BrokerWindowsServices.Open("AppRoute", 1 | 4 | 32));
        DailyStopTrace.Call(StopDiagnostics, DailyStopPhase.DriverConfig, () => BrokerWindowsServices.VerifyConfig(driver, 1, installation.DriverImage));
        uint state = DailyStopTrace.Call(StopDiagnostics, DailyStopPhase.DriverState, () => BrokerWindowsServices.Query(driver).State);
        StopDiagnostics?.Record(DailyStopPhase.DriverState, DailyStopResult.Observed, unchecked((int)state));
        if (state != 4)
            throw new IOException("Unexpected driver state; unload refused.");
        DailyStopTrace.Call(StopDiagnostics, DailyStopPhase.DriverStop, () => BrokerWindowsServices.Stop(driver));
        uint? last = null;
        await DailyStopTrace.Await(StopDiagnostics, DailyStopPhase.DriverWait, () => BrokerWindowsServices.WaitState(driver, 1, current =>
        {
            if (last != current)
            {
                StopDiagnostics?.Record(DailyStopPhase.DriverWait, DailyStopResult.Observed, unchecked((int)current));
                last = current;
            }
        }));
        owned = false;
    }
}
