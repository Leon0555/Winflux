using System.Diagnostics;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed partial class WindowsBrokerRuntime
{
    public Task<bool> CleanupBeforeWorkerAsync(Guid run, long savedRevision)
        => CleanupOwnedDailyRunAsync(run, savedRevision, null);

    public Task<bool> CleanupAfterWorkerExitAsync(DailyPrivateRun original)
        => CleanupOwnedDailyRunAsync(original.RunId, original.SavedRevision, original);

    // Same broker and original SCM load only. No replacement worker or new IOCTL session.
    private Task<bool> CleanupOwnedDailyRunAsync(Guid run, long savedRevision, DailyPrivateRun? original) => Task.Run(async () =>
    {
        if (!owned || run == Guid.Empty || savedRevision < 1)
            return false;
        var current = BrokerInstallation.LoadCurrent(readOnlyExistingRuntime: true);
        if (current.OwnerSid != installation.OwnerSid ||
            current.Root != installation.Root ||
            current.ManifestSha256 != installation.ManifestSha256 ||
            current.InstallMarkerSha256 != installation.InstallMarkerSha256)
            throw new InvalidDataException();
        using var broker = BrokerWindowsServices.Open(BrokerInstallation.ServiceName, 1 | 4);
        using var driver = BrokerWindowsServices.Open("AppRoute", 1 | 4);
        var snapshot = new QuiescenceInstallation(
            current.OwnerSid, current.Root, current.Image, current.DriverImage, current.WorkerMutex,
            current.InstallMarkerSha256, current.ManifestSha256);
        string database = Path.Combine(current.DataDirectory, "experiment.db");
        string? intent = original is null ? null : Path.Combine(current.DataDirectory, $"run-{run:D}.json");
        byte[]? expected = original is null ? null : RoutingStore.Bytes(original);
        void VerifyIntent()
        {
            if (intent is null || expected is null)
                throw new InvalidOperationException();
            BrokerInstallation.AssertProtected(intent, false, false);
            if (!BrokerInstallation.ReadBounded(intent).SequenceEqual(expected))
                throw new InvalidDataException("Original daily worker intent changed.");
        }
        void VerifyOriginal()
        {
            BrokerWindowsServices.VerifyConfig(
                broker,
                16,
                $"\"{current.Image}\" {DailyModes.Service} \"{Path.Combine(current.Root, "owner-config.json")}\"",
                "LocalSystem");
            using var self = Process.GetCurrentProcess();
            var status = BrokerWindowsServices.Query(broker);
            BrokerRecovery.ValidateBroker(status.State, status.ProcessId, (uint)self.Id, BrokerProcessTrust.IsFixedSystemProcess(self, current.Image));
            BrokerWindowsServices.VerifyConfig(driver, 1, current.DriverImage);
            QuiescenceProcessProbe.AssertNoOtherFixedImage(current.Image);
            WindowsQuiescenceProbe.AssertWorkerMutexAbsent(current.WorkerMutex);
            if (original is not null)
            {
                var identity = ExperimentalHostProcessIdentity.ReadCurrent();
                if (original.BrokerProcessId != identity.ProcessId || original.BrokerCreationFileTime != identity.CreationFileTime ||
                    Directory.EnumerateFiles(current.DataDirectory, "run-*.json").Any(path => path != intent))
                    throw new InvalidDataException("Original daily worker ownership changed.");
                VerifyIntent();
                return;
            }
            if (Directory.EnumerateDirectories(current.DataDirectory).Any() || !Directory.EnumerateFiles(current.DataDirectory).SequenceEqual(new[] { database }))
                throw new InvalidDataException("Unexpected runtime/intent before worker recovery.");
            BrokerInstallation.AssertProtected(database, false, false);
            var state = new RoutingStore(database, current.OwnerSid).Read();
            if (state.RunId != run ||
                state.SavedRevision != savedRevision ||
                state.State is not (ExperimentalRunState.Starting or ExperimentalRunState.Unknown) ||
                state.ActivePublicationId is not null)
                throw new InvalidDataException("Original pre-worker state no longer matches.");
        }
        VerifyOriginal();
        uint initial = BrokerWindowsServices.Query(driver).State;
        if (initial != 4 && (original is null || initial != 1))
            throw new InvalidDataException("Original loaded driver state not proven.");
        void VerifyStopped()
        {
            if (BrokerWindowsServices.Query(driver).State != 1)
                throw new InvalidDataException("SCM driver Stop not confirmed.");
            ExperimentalQuiescence.ValidateResiduals(new WindowsQuiescenceProbe().ObserveResiduals(snapshot, 4, 1));
        }
        if (original is null)
        {
            await BrokerRecovery.CompleteAsync(true, async () =>
            {
                VerifyOriginal();
                await UnloadOwnedDriverAsync();
            }, () =>
            {
                VerifyOriginal();
                VerifyStopped();
            }, () => { });
        }
        else
        {
            if (initial == 4)
                await DailyStopTrace.Await(StopDiagnostics, DailyStopPhase.DriverUnload, UnloadOwnedDriverAsync);
            VerifyOriginal();
            DailyStopTrace.Call(StopDiagnostics, DailyStopPhase.ReleaseValidation, VerifyStopped);
            DailyStopTrace.Call(StopDiagnostics, DailyStopPhase.IntentDelete, () =>
            {
                VerifyIntent();
                File.Delete(intent!);
            });
            owned = false;
        }
        return true;
    });
}
