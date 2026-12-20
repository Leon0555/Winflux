using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AppRoute.Service;

internal static class ExperimentalBrokerScm
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void ServiceMain(uint count, IntPtr arguments);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint Handler(uint control, uint eventType, IntPtr data, IntPtr context);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? Name;
        public ServiceMain? Main;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, State, Accepted, Win32Exit, SpecificExit, Checkpoint, WaitHint;
    }
    internal static void Run(
        string configPath,
        bool daily = false,
        Func<BrokerInstallation, DailyStore, DailyRecentConnections, IDailyAttributedRuntime>? attributedFactory = null)
    {
        if (attributedFactory is not null && !daily)
            throw new ArgumentException("Attributed runtime requires the daily service.", nameof(attributedFactory));
        // Connect promptly: protected installation hashing and SCM validation are inside ServiceMain.
        ServiceMain main = (_, _) => ServiceBody(configPath, daily, attributedFactory);
        Entry[] entries = [new() { Name = BrokerInstallation.ServiceName, Main = main }, new()];
        if (!StartServiceCtrlDispatcher(entries))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        GC.KeepAlive(main);
    }
    private static void ServiceBody(
        string configPath,
        bool daily,
        Func<BrokerInstallation, DailyStore, DailyRecentConnections, IDailyAttributedRuntime>? attributedFactory)
    {
        using var stop = new CancellationTokenSource();
        int stopping = 0, running = 0;
        uint checkpoint = 0;
        var statusSync = new object();
        IntPtr statusHandle = IntPtr.Zero;
        void Report(uint state, uint error = 0)
        {
            lock (statusSync)
            {
                var status = new ServiceStatus
                {
                    Type = 16,
                    State = state,
                    Accepted = state == 4 ? 5u : 0,
                    Win32Exit = error,
                    SpecificExit = error == 1066 ? 1u : 0,
                    Checkpoint = state is 2 or 3 ? ++checkpoint : 0,
                    WaitHint = state is 2 or 3 ? 10000u : 0
                };
                if (statusHandle != IntPtr.Zero && !SetServiceStatus(statusHandle, ref status))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        Handler handler = (control, _, _, _) =>
        {
            if (control is 1 or 5)
            {
                Interlocked.Exchange(ref stopping, 1);
                _ = Task.Run(() => stop.Cancel());
            }
            return 0;
        };
        statusHandle = RegisterServiceCtrlHandlerEx(BrokerInstallation.ServiceName, handler, IntPtr.Zero);
        if (statusHandle == IntPtr.Zero)
            return;
        uint code = 0;
        Report(2);
        using var heartbeat = new Timer(_ =>
        {
            try
            {
                if (Volatile.Read(ref stopping) != 0)
                    Report(3);
                else if (Volatile.Read(ref running) == 0)
                    Report(2);
            }
            catch (Exception) { }
        }, null, 1000, 1000);
        try
        {
            using var admission = daily ? DailyStartupAdmission.Enter() : null;
            var install = BrokerInstallation.LoadCurrent(configPath, attributed: attributedFactory is not null);
            using var maintenance = admission is null ? InstallationMaintenanceLease.Enter(install) : admission.AcquireRuntime(() => InstallationMaintenanceLease.Enter(install));
            using (var service = BrokerWindowsServices.Open(BrokerInstallation.ServiceName, 1 | 4))
                BrokerWindowsServices.VerifyConfig(
                    service,
                    16,
                    $"\"{install.Image}\" {(daily ? DailyModes.Service : BrokerInstallation.ServiceMode)} \"{configPath}\"",
                    "LocalSystem",
                    attributedBroker: attributedFactory is not null);
            using (var selfAcl = new WindowsBrokerSelfAcl())
                BrokerOwnerInspection.Enable(install.OwnerSid, selfAcl);
            if (daily)
            {
                DailyStore store;
                if (attributedFactory is not null)
                    store = DailyAttributedFirstInstall.Open(install);
                else
                {
                    string database = Path.Combine(install.DataDirectory, "experiment.db");
                    BrokerInstallation.AssertProtected(database, false, false);
                    store = new DailyStore(database, install.OwnerSid);
                }
                var recent = new DailyRecentConnections();
                IDailyRunRuntime runtime = attributedFactory is null ? DailyManagedRuntime.Windows(install, store, recent) : attributedFactory(install, store, recent) ?? throw new InvalidOperationException("Attributed runtime factory returned no runtime.");
                var dailyBroker = new DailyBroker(install.OwnerSid, store, runtime, recent: recent,
                    verifyPreviousExit: attributedFactory is null ? null : () => QuiescenceProcessProbe.AssertNoOtherFixedImage(install.Image));
                dailyBroker.InitializeAsync().GetAwaiter().GetResult();
                try
                {
                    new DailyBrokerPipe(dailyBroker, install.OwnerSid).RunAsync(stop.Token, () =>
                    {
                        if (Volatile.Read(ref stopping) == 0)
                        {
                            Interlocked.Exchange(ref running, 1);
                            Report(4);
                        }
                    }).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                finally
                {
                    Interlocked.Exchange(ref stopping, 1);
                    Report(3);
                    dailyBroker.ShutdownAsync().GetAwaiter().GetResult();
                }
                goto ServiceCompleted;
            }
            var broker = new ExperimentalBroker(
                install.OwnerSid,
                new ExperimentalBrokerStore(Path.Combine(install.DataDirectory, "experiment.db")),
                new WindowsBrokerRuntime(install));
            broker.InitializeAsync().GetAwaiter().GetResult();
            try
            {
                new ExperimentalBrokerPipe(broker, install.OwnerSid).RunAsync(stop.Token, () =>
                {
                    if (Volatile.Read(ref stopping) == 0)
                    {
                        Interlocked.Exchange(ref running, 1);
                        Report(4);
                    }
                }).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally
            {
                Interlocked.Exchange(ref stopping, 1);
                Report(3);
                broker.ShutdownAsync().GetAwaiter().GetResult(); // StopPending until real original completion.
            }
        ServiceCompleted:
            ;
        }
        catch (Exception)
        {
            code = 1066;
        }
        heartbeat.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Report(1, code);
        GC.KeepAlive(handler);
    }
    [DllImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", CharSet = CharSet.Unicode, SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool StartServiceCtrlDispatcher([In] Entry[] entries);
    [DllImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, Handler handler, IntPtr context);
    [DllImport("advapi32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);
}
