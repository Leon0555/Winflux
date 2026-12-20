using System.Diagnostics;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal static class BrokerRecovery
{
    internal static void ValidateBroker(uint state, uint brokerPid, uint selfPid, bool trusted)
    {
        if (state != 4 || brokerPid != selfPid || selfPid == 0 || !trusted)
            throw new BrokerRecoveryException("recovery_broker_identity_mismatch");
    }
    internal static void ValidateOriginalBrokerIntent(PrivateWorkerRun? intent, bool owned, ExperimentalHostProcessIdentity self)
    {
        if (owned && intent is not null && (intent.BrokerProcessId != self.ProcessId || intent.BrokerCreationFileTime != self.CreationFileTime))
            throw new BrokerRecoveryException("recovery_intent_broker_mismatch");
    }
    internal static void ValidateIntent(PrivateWorkerRun? intent, Guid? run, bool owned, uint driverState)
    {
        if (driverState is not (1 or 4))
            throw new BrokerRecoveryException("recovery_driver_transitioning");
        if (run == Guid.Empty || intent is not null && (run is null || intent.RunId != run || intent.Schema != "Winflux.Experimental.PrivateRun.v1" ||
            intent.BrokerProcessId == 0 || intent.BrokerCreationFileTime == 0 || !ExperimentalProtocol.IsValidDurationSeconds(intent.DurationSeconds) || ExperimentalValidation.ValidateConfiguration(intent.Configuration).Count != 0))
            throw new BrokerRecoveryException("recovery_intent_mismatch");
        if (driverState == 4 && !owned && intent is null)
            throw new BrokerRecoveryException("recovery_driver_ownership_unproven");
    }
    // One stop only. A late original stop remains awaited; no second worker or unload retry.
    internal static async Task CompleteAsync(bool running, Func<Task> stop, Action verify, Action archive)
    {
        if (running)
            await stop();
        verify();
        archive();
        verify();
    }
}

internal sealed partial class WindowsBrokerRuntime
{
    public Task RecoverAsync(ExperimentalState target) => Task.Run(async () =>
    {
        string checking = "recovery_protected_installation_unconfirmed";
        try
        {
            var current = BrokerInstallation.LoadCurrent(readOnlyExistingRuntime: true);
            if (current.OwnerSid != installation.OwnerSid ||
                current.Root != installation.Root ||
                current.ManifestSha256 != installation.ManifestSha256 ||
                current.InstallMarkerSha256 != installation.InstallMarkerSha256)
                throw new BrokerRecoveryException("recovery_installation_mismatch");
            checking = "recovery_scm_configuration_unconfirmed";
            using var broker = BrokerWindowsServices.Open(BrokerInstallation.ServiceName, 1 | 4);
            using var driver = BrokerWindowsServices.Open("AppRoute", 1 | 4 | 32);
            void VerifyBroker()
            {
                checking = "recovery_scm_configuration_unconfirmed";
                BrokerWindowsServices.VerifyConfig(
                    broker,
                    16,
                    $"\"{current.Image}\" {BrokerInstallation.ServiceMode} \"{Path.Combine(current.Root, "owner-config.json")}\"",
                    "LocalSystem");
                using var self = Process.GetCurrentProcess();
                var b = BrokerWindowsServices.Query(broker);
                BrokerRecovery.ValidateBroker(b.State, b.ProcessId, (uint)self.Id, BrokerProcessTrust.IsFixedSystemProcess(self, current.Image));
                BrokerWindowsServices.VerifyConfig(driver, 1, current.DriverImage);
            }
            void VerifyNoWorker()
            {
                try
                {
                    QuiescenceProcessProbe.AssertNoOtherFixedImage(current.Image);
                }
                catch (Exception)
                {
                    throw new BrokerRecoveryException("recovery_worker_or_process_unconfirmed");
                }
                try
                {
                    WindowsQuiescenceProbe.AssertWorkerMutexAbsent(current.WorkerMutex);
                }
                catch (Exception)
                {
                    throw new BrokerRecoveryException("recovery_worker_mutex_unconfirmed");
                }
            }
            VerifyBroker();
            VerifyNoWorker();
            string? intentPath = target.RunId is { } run ? Path.Combine(current.DataDirectory, $"run-{run:D}.json") : null;
            checking = "recovery_runtime_or_database_unconfirmed";
            byte[]? intentBytes = ReadRecoveryRuntime(current, target, intentPath);
            checking = "recovery_intent_unreadable";
            var intent = intentBytes is null ? null : ExperimentalProtocol.Parse<PrivateWorkerRun>(intentBytes);
            BrokerRecovery.ValidateOriginalBrokerIntent(intent, owned, ExperimentalHostProcessIdentity.ReadCurrent());
            checking = "recovery_scm_configuration_unconfirmed";
            uint initial = BrokerWindowsServices.Query(driver).State;
            BrokerRecovery.ValidateIntent(intent, target.RunId, owned, initial);
            var install = new QuiescenceInstallation(
                current.OwnerSid, current.Root, current.Image, current.DriverImage, current.WorkerMutex,
                current.InstallMarkerSha256, current.ManifestSha256);
            void VerifyStopped()
            {
                VerifyBroker();
                VerifyNoWorker();
                checking = "recovery_stop_unconfirmed";
                uint state = BrokerWindowsServices.Query(driver).State;
                if (state != 1)
                    throw new BrokerRecoveryException("recovery_driver_not_stopped");
                try
                {
                    ExperimentalQuiescence.ValidateResiduals(new WindowsQuiescenceProbe().ObserveResiduals(install, 4, state));
                }
                catch (Exception)
                {
                    throw new BrokerRecoveryException("recovery_native_residue_unconfirmed");
                }
            }
            await BrokerRecovery.CompleteAsync(initial == 4, async () =>
            {
                // Recheck independently immediately before the single owned/intent-proven unload.
                VerifyBroker();
                VerifyNoWorker();
                checking = "recovery_stop_unconfirmed";
                if (BrokerWindowsServices.Query(driver).State != 4)
                    throw new BrokerRecoveryException("recovery_driver_transitioning");
                BrokerWindowsServices.Stop(driver);
                while (true)
                {
                    uint state = BrokerWindowsServices.Query(driver).State;
                    if (state == 1)
                        break;
                    if (state is not (3 or 4))
                        throw new BrokerRecoveryException("recovery_driver_transitioning");
                    await Task.Delay(100); // Retain original operation; no repeat ControlService.
                }
            }, VerifyStopped, () =>
            {
                if (intentBytes is not null)
                {
                    // Archive original bytes transactionally before removing the exact stale intent.
                    checking = "recovery_archive_unconfirmed";
                    var store = OpenRecoveryStore(current, target);
                    store.ArchiveRecoveryIntent(target.RunId!.Value, intentBytes);
                    BrokerInstallation.AssertProtected(intentPath!, false, false);
                    if (!BrokerInstallation.ReadBounded(intentPath!).SequenceEqual(intentBytes))
                        throw new BrokerRecoveryException("recovery_intent_changed");
                    checking = "recovery_intent_removal_unconfirmed";
                    File.Delete(intentPath!);
                }
                checking = "recovery_runtime_or_database_unconfirmed";
                if (ReadRecoveryRuntime(current, target, null) is not null)
                    throw new BrokerRecoveryException("recovery_runtime_unconfirmed");
            });
            owned = false;
        }
        catch (BrokerRecoveryException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new BrokerRecoveryException(checking);
        }
    });
    private static ExperimentalBrokerStore OpenRecoveryStore(BrokerInstallation install, ExperimentalState target)
    {
        string path = Path.Combine(install.DataDirectory, "experiment.db");
        if (!File.Exists(path))
            throw new BrokerRecoveryException("recovery_database_missing");
        BrokerInstallation.AssertProtected(path, false, false);
        var store = new ExperimentalBrokerStore(path);
        store.BindOwner(install.OwnerSid);
        var state = store.Read();
        if (state.RunId != target.RunId || state.SavedRevision != target.SavedRevision ||
            JsonSerializer.Serialize(state.SavedConfiguration, ExperimentalBrokerStore.Json) != JsonSerializer.Serialize(target.SavedConfiguration, ExperimentalBrokerStore.Json))
            throw new BrokerRecoveryException("recovery_saved_state_mismatch");
        return store;
    }
    private static byte[]? ReadRecoveryRuntime(BrokerInstallation install, ExperimentalState target, string? permittedIntent)
    {
        BrokerInstallation.AssertProtected(install.DataDirectory, true);
        if (Directory.EnumerateDirectories(install.DataDirectory).Any())
            throw new BrokerRecoveryException("recovery_runtime_layout_unconfirmed");
        byte[]? bytes = null;
        foreach (string path in Directory.EnumerateFiles(install.DataDirectory))
        {
            if (string.Equals(path, Path.Combine(install.DataDirectory, "experiment.db"), StringComparison.OrdinalIgnoreCase))
                continue;
            if (permittedIntent is null || !string.Equals(path, permittedIntent, StringComparison.OrdinalIgnoreCase))
                throw new BrokerRecoveryException("recovery_runtime_layout_unconfirmed");
            BrokerInstallation.AssertProtected(path, false, false);
            bytes = BrokerInstallation.ReadBounded(path);
        }
        OpenRecoveryStore(install, target);
        return bytes;
    }
}
