using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Service;

// All native calls in this adapter are READ-ONLY. Tests never construct/invoke this adapter's probes.
internal sealed class WindowsQuiescenceProbe(
    QuiescenceTrace? trace = null,
    uint expectedStartType = 3,
    bool retired = false,
    bool daily = false,
    bool? dailyRuntime = null) : IQuiescenceProbe
{
    public QuiescenceInstallation VerifyInstallationReadOnly()
    {
        var install = BrokerInstallation.LoadCurrent(readOnlyExistingRuntime: true, trace: trace);
        return new(install.OwnerSid, install.Root, install.Image, install.DriverImage, install.WorkerMutex, install.InstallMarkerSha256, install.ManifestSha256);
    }
    public QuiescenceNativeEvidence ObserveNative(QuiescenceInstallation install)
    {
        if (retired)
        {
            var absent = BrokerWindowsServices.ObserveFixedServiceAbsence(trace: trace);
            return ObserveResiduals(install, 0, 0, absent.Broker, absent.Driver);
        }
        using var broker = QuiescenceTrace.Own(
            trace,
            QuiescencePhase.ScmBrokerOpen,
            QuiescencePhase.ScmBrokerDispose,
            () => BrokerWindowsServices.Open(BrokerInstallation.ServiceName, 1 | 4));
        using var driver = QuiescenceTrace.Own(
            trace,
            QuiescencePhase.ScmDriverOpen,
            QuiescencePhase.ScmDriverDispose,
            () => BrokerWindowsServices.Open("AppRoute", 1 | 4));
        QuiescenceTrace.Call(
            trace,
            QuiescencePhase.ScmBrokerConfig,
            () => BrokerWindowsServices.VerifyConfig(
            broker.Value,
            16,
            $"\"{install.Image}\" {(daily ? DailyModes.Service : BrokerInstallation.ServiceMode)} \"{Path.Combine(install.InstallRoot, "owner-config.json")}\"",
            "LocalSystem",
            expectedStartType));
        QuiescenceTrace.Call(
            trace,
            QuiescencePhase.ScmDriverConfig,
            () => BrokerWindowsServices.VerifyConfig(driver.Value, 1, install.DriverImage, expectedStartType: expectedStartType));
        var b = QuiescenceTrace.Call(trace, QuiescencePhase.ScmBrokerStatus, () => BrokerWindowsServices.Query(broker.Value));
        var d = QuiescenceTrace.Call(trace, QuiescencePhase.ScmDriverStatus, () => BrokerWindowsServices.Query(driver.Value));
        // SCM documents ProcessId as invalid in SERVICE_STOPPED. Do not interpret that field as
        // absence; the separate held-handle/generation process snapshot supplies that evidence.
        if (b.State != 1 || d.State != 1)
            throw new InvalidDataException("SCM objects are not independently stopped.");
        return ObserveResiduals(install, b.State, d.State);
    }
    internal QuiescenceNativeEvidence ObserveResiduals(
        QuiescenceInstallation install,
        uint brokerState,
        uint driverState,
        int? brokerOpenError = null,
        int? driverOpenError = null)
    {
        QuiescenceTrace.Call(trace, QuiescencePhase.ExactSelfProcess, () => QuiescenceProcessProbe.AssertNoOtherFixedImage(install.Image, trace));
        AssertWorkerMutexAbsent(install.WorkerMutex, trace);
        return ObserveMappings(brokerState, driverState, brokerOpenError, driverOpenError);
    }
    internal static void AssertWorkerMutexAbsent(string name, QuiescenceTrace? trace = null)
    {
        int mutexError = 0;
        using (var mutex = QuiescenceTrace.Own(trace, QuiescencePhase.MutexOpen, QuiescencePhase.MutexDispose, () =>
        {
            var handle = OpenMutex(0x100000, false, name);
            mutexError = Marshal.GetLastPInvokeError();
            return handle;
        }))
        {
            trace?.NativeResult(QuiescencePhase.MutexOpen, unchecked((uint)mutexError));
            if (!mutex.Value.IsInvalid || mutexError != 2)
                throw new InvalidDataException("Worker mutex is present or absence is ambiguous.");
        }
    }
    private QuiescenceNativeEvidence ObserveMappings(uint brokerState, uint driverState, int? brokerOpenError, int? driverOpenError)
    {
        // Never open/close the device: Driver.cpp's IRP_MJ_CLEANUP calls ArSuspend.
        // Query the exact DOS-device mapping without dispatching driver create/cleanup.
        int deviceError = QuiescenceTrace.Call(trace, QuiescencePhase.DosMapping, () =>
        {
            var mapping = new StringBuilder(4096);
            uint mapped = QueryDosDevice("AppRoute", mapping, (uint)mapping.Capacity);
            return mapped == 0 ? Marshal.GetLastPInvokeError() : 0;
        });
        trace?.NativeResult(QuiescencePhase.DosMapping, unchecked((uint)deviceError));
        var wfp = QuiescenceWfpProbe.ReadExactResults(trace);
        return new(
            brokerState,
            driverState,
            brokerOpenError is null && driverOpenError is null,
            true,
            false,
            false,
            true,
            deviceError,
            wfp.Provider,
            wfp.Sublayer,
            wfp.Callouts,
            brokerOpenError,
            driverOpenError);
    }
    public QuiescenceRuntimeEvidence ObserveRuntimeReadOnly(QuiescenceInstallation install) =>
        QuiescenceRuntimeReader.Read(Path.Combine(install.InstallRoot, "runtime"), install.OwnerSid,
            (path, directory) => BrokerInstallation.AssertProtected(path, directory, requireProtected: directory), trace, dailyRuntime ?? daily);

    [DllImport("kernel32.dll", EntryPoint = "OpenMutexW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle OpenMutex(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, string name);
    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string name, StringBuilder mapping, uint chars);
}

internal static class QuiescenceWfpProbe
{
    // Exact original driver/K1 keys; do not enumerate/delete another provider's objects.
    private static readonly Guid Provider = new("6904d301-2a22-4cf1-9a56-b04cef823101");
    private static readonly Guid Sublayer = new("6904d302-2a22-4cf1-9a56-b04cef823101");
    private static readonly Guid[] Callouts =
    [new("6904d310-2a22-4cf1-9a56-b04cef823101"), new("6904d311-2a22-4cf1-9a56-b04cef823101"), new("6904d312-2a22-4cf1-9a56-b04cef823101"), new("6904d313-2a22-4cf1-9a56-b04cef823101")];
    private delegate uint GetObject(IntPtr engine, in Guid key, out IntPtr memory);
    internal static (uint Provider, uint Sublayer, uint[] Callouts) ReadExactResults(QuiescenceTrace? trace = null)
    {
        IntPtr engine = QuiescenceTrace.Call(trace, QuiescencePhase.WfpOpen, () =>
        {
            uint status = FwpmEngineOpen(null, 10, IntPtr.Zero, IntPtr.Zero, out IntPtr handle);
            if (status != 0)
                throw new Win32Exception(unchecked((int)status));
            return handle;
        });
        try
        {
            return (Read(engine, Provider, FwpmProviderGetByKey, trace, QuiescencePhase.WfpProvider),
                Read(engine, Sublayer, FwpmSubLayerGetByKey, trace, QuiescencePhase.WfpSublayer),
                Callouts.Select((key, index) => Read(engine, key, FwpmCalloutGetByKey, trace, (QuiescencePhase)((int)QuiescencePhase.WfpCallout0 + index))).ToArray());
        }
        finally
        {
            QuiescenceTrace.Call(trace, QuiescencePhase.WfpClose, () =>
        {
            if (FwpmEngineClose(engine) != 0)
                throw new IOException("WFP engine close result unknown.");
        });
        }
    }
    private static uint Read(IntPtr engine, Guid key, GetObject getter, QuiescenceTrace? trace, QuiescencePhase phase)
    {
        return QuiescenceTrace.Call(trace, phase, () =>
        {
            IntPtr memory = IntPtr.Zero;
            try
            {
                uint code = getter(engine, in key, out memory);
                trace?.NativeResult(phase, code);
                return code;
            }
            finally
            {
                if (memory != IntPtr.Zero)
                    QuiescenceTrace.Call(trace, QuiescencePhase.WfpFree, () => FwpmFreeMemory(ref memory));
            }
        });
    }
    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmEngineOpen0", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint FwpmEngineOpen(string? server, uint auth, IntPtr identity, IntPtr session, out IntPtr engine);
    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmEngineClose0", ExactSpelling = true)] private static extern uint FwpmEngineClose(IntPtr engine);
    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmProviderGetByKey0", ExactSpelling = true)] private static extern uint FwpmProviderGetByKey(IntPtr engine, in Guid key, out IntPtr memory);
    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmSubLayerGetByKey0", ExactSpelling = true)] private static extern uint FwpmSubLayerGetByKey(IntPtr engine, in Guid key, out IntPtr memory);
    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmCalloutGetByKey0", ExactSpelling = true)] private static extern uint FwpmCalloutGetByKey(IntPtr engine, in Guid key, out IntPtr memory);
    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmFreeMemory0", ExactSpelling = true)] private static extern void FwpmFreeMemory(ref IntPtr memory);
}
