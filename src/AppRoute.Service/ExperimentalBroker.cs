using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed record BrokerWorkerStart(Guid RunId, int? DurationSeconds, ExperimentalConfiguration Configuration);
internal sealed record BrokerWorkerObservation(string Kind, Guid RunId, long? ObservedNativeRevision, bool GateOpen, bool NormalStopConfirmed, bool SocketsClosed, bool ControlPending,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] WorkerStartupFailure? StartupFailure = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DailyWorkerEvidence? Daily = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] JsonElement? Capture = null);
internal interface IBrokerWorker : IAsyncDisposable
{
    Task Completion
    {
        get;
    }
    Task FirstObservation
    {
        get;
    }
    Task AuthorizeStartAsync(Guid runId, CancellationToken beforeLaunch);
    Task SendStopAsync(Guid runId);
    // Completed only after a validated terminal record AND the exact original process exits zero.
    bool ConfirmedNormalExit
    {
        get;
    }
    bool ConfirmedProcessExit => false;
}
internal interface IBrokerRuntime
{
    Task<bool> HasUnknownExistingObjectsAsync();
    Task LoadFreshDriverAsync();
    Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start, Action<BrokerWorkerObservation> observe, CancellationToken beforeLaunch);
    Task UnloadOwnedDriverAsync();
    Task RecoverAsync(ExperimentalState target) => Task.FromException(new BrokerRecoveryException("recovery_not_supported"));
    Task<bool> CleanupBeforeWorkerAsync(Guid run, long savedRevision) => Task.FromResult(false);
    Task<bool> CleanupAfterWorkerExitAsync(DailyPrivateRun original) => Task.FromResult(false);
}
internal sealed class BrokerRecoveryException(string reason) : IOException(reason)
{
    internal string Reason { get; } = reason;
}

internal sealed class ExperimentalBroker
{
    private readonly string owner;
    private readonly ExperimentalBrokerStore store;
    private readonly IBrokerRuntime runtime;
    private readonly object sync = new();
    private ExperimentalState state;
    private IBrokerWorker? worker;
    private Task work = Task.CompletedTask;
    private bool shuttingDown;
    private CancellationTokenSource? runStop;
    private readonly TimeSpan observationTimeout;
    private readonly Func<Func<Task>, Task> dispatchRuntime;
    private readonly Func<TimeSpan, Task> observationDelay;
    private bool storeUsable;
    private bool recovering;
    private CancellationTokenSource? pendingRestart;
    internal ExperimentalBroker(
        string ownerSid,
        ExperimentalBrokerStore store,
        IBrokerRuntime runtime,
        TimeSpan? observationTimeout = null,
        Func<Func<Task>, Task>? dispatchRuntime = null,
        Func<TimeSpan, Task>? observationDelay = null)
    {
        owner = ownerSid;
        this.store = store;
        this.runtime = runtime;
        this.observationTimeout = observationTimeout ?? TimeSpan.FromSeconds(10);
        this.dispatchRuntime = dispatchRuntime ?? (operation => Task.Run(operation));
        this.observationDelay = observationDelay ?? Task.Delay;
        try
        {
            state = store.Read();
            store.BindOwner(ownerSid);
            storeUsable = true;
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            state = new()
            {
                State = ExperimentalRunState.Unavailable,
                SavedRevision = 0,
                ReasonCode = "experimental_store_incompatible"
            };
            return;
        }
        if (state.State is ExperimentalRunState.Starting or ExperimentalRunState.Running or ExperimentalRunState.Stopping or ExperimentalRunState.Unknown)
            Change(state with
            {
                State = ExperimentalRunState.Unknown,
                ReasonCode = "restart_requires_reconciliation"
            });
    }
    internal async Task InitializeAsync()
    {
        if (!storeUsable)
            return;
        Task<bool> probe = runtime.HasUnknownExistingObjectsAsync();
        if (await Task.WhenAny(probe, Task.Delay(observationTimeout)) != probe)
        {
            // Preserve and observe the original operation; do not adopt objects if it later reports clean.
            work = ObserveProbe(probe);
            lock (sync)
            {
                try
                {
                    Unknown("startup_probe_pending");
                }
                catch (Exception) { }
            }
            return;
        }
        bool unknown;
        try
        {
            unknown = await probe;
        }
        catch
        {
            unknown = true;
        }
        lock (sync)
            if (unknown)
                Change(state with
                {
                    State = ExperimentalRunState.Unknown,
                    ReasonCode = "existing_objects_unknown"
                });
    }
    private static async Task ObserveProbe(Task<bool> probe)
    {
        try
        {
            await probe;
        }
        catch (Exception) { }
    }
    internal ExperimentalResponse Handle(byte[] bytes, string actualCallerSid)
    {
        Guid id = Guid.Empty;
        try
        {
            var request = ExperimentalProtocol.Parse<ExperimentalRequest>(bytes);
            id = request.RequestId;
            if (actualCallerSid != owner)
                throw new ExperimentalBrokerException(ExperimentalProtocol.Unauthorized);
            var errors = ExperimentalValidation.Validate(request);
            if (errors.Count != 0)
                throw new ExperimentalBrokerException(errors[0].Code);
            lock (sync)
            {
                if (request.Operation == ExperimentalProtocol.GetState)
                    return Ok(id, state);
                if (!storeUsable)
                    throw new ExperimentalBrokerException(ExperimentalProtocol.Unavailable);
                string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Operation + "\n" + request.Payload.GetRawText())));
                var replay = store.Lookup(owner, id, fingerprint);
                if (replay is not null)
                    return replay;
                if (state.State == ExperimentalRunState.Unknown && request.Operation == ExperimentalProtocol.Save)
                    throw new ExperimentalBrokerException(ExperimentalProtocol.OutcomeUnknown);
                if (shuttingDown)
                    throw new ExperimentalBrokerException(ExperimentalProtocol.Unavailable);
                ExperimentalState next;
                ExperimentalResponse response;
                Action? dispatch = null;
                switch (request.Operation)
                {
                    case ExperimentalProtocol.Save:
                        var save = Payload<ExperimentalSavePayload>(request);
                        if (save.ExpectedSavedRevision != state.SavedRevision)
                            throw new ExperimentalBrokerException(ExperimentalProtocol.RevisionConflict);
                        // Drafts are syntactically canonical local paths; actual filesystem/WFP identity is
                        // resolved by the fixed SYSTEM worker before its first driver call, never executed.
                        foreach (var rule in save.Configuration.Rules)
                            BrokerInstallation.ValidateLocalPath(rule.Executable);
                        next = state with
                        {
                            SavedRevision = checked(state.SavedRevision + 1),
                            SavedConfiguration = save.Configuration
                        };
                        response = Ok(id, new ExperimentalSaveResult(next.SavedRevision));
                        break;
                    case ExperimentalProtocol.Start:
                        var start = Payload<ExperimentalStartPayload>(request);
                        if (start.ExpectedSavedRevision != state.SavedRevision || state.SavedConfiguration is null)
                            throw new ExperimentalBrokerException(ExperimentalProtocol.RevisionConflict);
                        if (state.State == ExperimentalRunState.Unknown)
                        {
                            if (recovering)
                                throw new ExperimentalBrokerException(ExperimentalProtocol.RunConflict);
                            var replacement = Guid.NewGuid();
                            var prior = work;
                            var target = state;
                            var restart = new BrokerWorkerStart(replacement, start.DurationSeconds, state.SavedConfiguration);
                            next = state with
                            {
                                ReasonCode = "recovery_start_requested"
                            };
                            response = Ok(id, new ExperimentalAccepted(replacement));
                            dispatch = () => BeginRecovery(prior, target, restart);
                            break;
                        }
                        if (!work.IsCompleted || state.State is not (ExperimentalRunState.Idle or ExperimentalRunState.Stopped))
                            throw new ExperimentalBrokerException(ExperimentalProtocol.RunConflict);
                        var run = Guid.NewGuid();
                        var snapshot = state.SavedConfiguration;
                        next = state with
                        {
                            State = ExperimentalRunState.Starting,
                            RunId = run,
                            AppliedSavedRevision = state.SavedRevision,
                            ObservedNativeRevision = null,
                            ReasonCode = "preparing"
                        };
                        response = Ok(id, new ExperimentalAccepted(run));
                        dispatch = () =>
                        {
                            runStop = new();
                            work = dispatchRuntime(() => RunAsync(new(run, start.DurationSeconds, snapshot), runStop.Token));
                        };
                        break;
                    case ExperimentalProtocol.Stop:
                        var stop = Payload<ExperimentalStopPayload>(request);
                        if (state.RunId != stop.RunId)
                            throw new ExperimentalBrokerException(ExperimentalProtocol.RunConflict);
                        if (state.State == ExperimentalRunState.Unknown)
                        {
                            var prior = work;
                            var target = state;
                            next = state with
                            {
                                ReasonCode = "recovery_stop_requested"
                            };
                            response = Ok(id, new ExperimentalAccepted(stop.RunId ?? Guid.NewGuid()));
                            dispatch = () =>
                            {
                                pendingRestart?.Cancel();
                                if (!recovering)
                                    BeginRecovery(prior, target, null);
                                else
                                {
                                    runStop?.Cancel();
                                    if (worker is { } original && target.RunId is { } originalRun)
                                        _ = StopWorkerObserved(original, originalRun);
                                }
                            };
                            break;
                        }
                        if (state.RunId != stop.RunId ||
                            state.State is not (ExperimentalRunState.Starting or ExperimentalRunState.Running or ExperimentalRunState.Stopping))
                            throw new ExperimentalBrokerException(ExperimentalProtocol.RunConflict);
                        if (stop.RunId is not { } stopRun)
                            throw new ExperimentalBrokerException(ExperimentalProtocol.RunConflict);
                        next = state with
                        {
                            State = ExperimentalRunState.Stopping,
                            ReasonCode = "stop_requested"
                        };
                        response = Ok(id, new ExperimentalAccepted(stopRun));
                        dispatch = () =>
                        {
                            runStop?.Cancel();
                            if (worker is { } current)
                                _ = StopWorkerObserved(current, stopRun);
                        };
                        break;
                    default:
                        throw new ExperimentalBrokerException(ExperimentalProtocol.InvalidRequest);
                }
                // Atomic durable intent+accepted response before dispatch; restart never replays runtime work.
                try
                {
                    store.Commit(owner, id, fingerprint, response, next);
                }
                catch
                {
                    state = state with
                    {
                        State = ExperimentalRunState.Unknown,
                        ReasonCode = "mutation_persistence_unknown"
                    };
                    throw new ExperimentalBrokerException(ExperimentalProtocol.OutcomeUnknown);
                }
                state = next;
                dispatch?.Invoke();
                return response;
            }
        }
        catch (ExperimentalBrokerException e)
        {
            return Error(id, e.Code);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or OverflowException)
        {
            return Error(id, ExperimentalProtocol.InvalidRequest);
        }
        catch (Exception)
        {
            return Error(id, ExperimentalProtocol.InternalError);
        }
    }
    private static T Payload<T>(ExperimentalRequest request) => ExperimentalProtocol.Parse<T>(Encoding.UTF8.GetBytes(request.Payload.GetRawText()));
    // Called only after atomic accepted intent commit, under sync. Never replace the old task.
    private void BeginRecovery(Task prior, ExperimentalState target, BrokerWorkerStart? restart)
    {
        recovering = true;
        pendingRestart = new();
        if (restart is null)
            pendingRestart.Cancel();
        runStop?.Cancel();
        if (worker is { } original && target.RunId is { } run)
            _ = StopWorkerObserved(original, run);
        var cancellation = pendingRestart;
        work = dispatchRuntime(() => RecoverAsync(prior, target, restart, cancellation));
    }
    private async Task RecoverAsync(Task prior, ExperimentalState target, BrokerWorkerStart? restart, CancellationTokenSource cancellation)
    {
        try
        {
            lock (sync)
                Change(state with
                {
                    State = ExperimentalRunState.Unknown,
                    ReasonCode = "recovery_waiting_original"
                });
            await prior; // Includes original launch/IOCTL/process and disposal, even after a timeout.
            lock (sync)
                Change(state with
                {
                    State = ExperimentalRunState.Unknown,
                    ReasonCode = "recovery_verifying_local"
                });
            Task originalRecovery = Task.Run(() => runtime.RecoverAsync(target));
            if (await Task.WhenAny(originalRecovery, Task.Delay(observationTimeout)) != originalRecovery)
                lock (sync)
                    Change(state with
                    {
                        State = ExperimentalRunState.Unknown,
                        ReasonCode = "recovery_native_pending"
                    });
            await originalRecovery; // Independent postchecks run after the real stop, even if late.
            lock (sync)
            {
                if (restart is null || cancellation.IsCancellationRequested || shuttingDown)
                {
                    Change(state with
                    {
                        State = ExperimentalRunState.Stopped,
                        ReasonCode = "recovery_verified_stopped"
                    });
                    return;
                }
                // Stop has priority until this single lock-protected transition. Later Stop targets
                // the new observed RunId and uses the ordinary cancellation/stop path.
                Change(state with
                {
                    State = ExperimentalRunState.Starting,
                    RunId = restart.RunId,
                    AppliedSavedRevision = state.SavedRevision,
                    ObservedNativeRevision = null,
                    ReasonCode = "recovery_verified_starting"
                });
                runStop = cancellation;
                recovering = false;
                pendingRestart = null;
            }
            await RunAsync(restart, cancellation.Token);
        }
        catch (BrokerRecoveryException error)
        {
            lock (sync)
                Change(state with
                {
                    State = ExperimentalRunState.Unknown,
                    ReasonCode = error.Reason
                });
        }
        catch (Exception)
        {
            lock (sync)
            {
                try
                {
                    Change(state with
                    {
                        State = ExperimentalRunState.Unknown,
                        ReasonCode = "recovery_unconfirmed"
                    });
                }
                catch (Exception) { }
            }
        }
        finally
        {
            lock (sync)
            if (ReferenceEquals(pendingRestart, cancellation))
            {
                recovering = false;
                pendingRestart = null;
            }
        }
    }
    private void Change(ExperimentalState next)
    {
        state = next;
        try
        {
            store.SaveState(next);
        }
        catch
        {
            state = next with
            {
                State = ExperimentalRunState.Unknown,
                ReasonCode = "state_persistence_failed"
            };
            throw;
        }
    }
    private void Observe(BrokerWorkerObservation value)
    {
        lock (sync)
        {
            if (state.RunId != value.RunId)
                return;
            try
            {
                ManagedBrokerWorker.ValidateObservation(value, value.RunId);
            }
            catch (InvalidDataException)
            {
                Unknown("invalid_worker_observation");
                return;
            }
            if (value.ObservedNativeRevision is > 0)
                Change(state with
                {
                    ObservedNativeRevision = value.ObservedNativeRevision
                });
            if (value.Kind == "unknown" || value.ControlPending)
            {
                Unknown(value.StartupFailure?.Phase == nameof(WorkerStartupPhase.ProcessIdentity) ? "worker_identity_unconfirmed" : "worker_outcome_unknown");
                return;
            }
            if (value.Kind == "ready" && value.GateOpen && value.ObservedNativeRevision is > 0 && state.State == ExperimentalRunState.Starting)
                Change(state with
                {
                    State = ExperimentalRunState.Running,
                    ReasonCode = "experimental_readback"
                });
        }
    }
    private void Unknown(string reason)
    {
        try
        {
            Change(state with
            {
                State = ExperimentalRunState.Unknown,
                ReasonCode = reason
            });
        }
        finally
        {
            if (worker is { } current && state.RunId is { } run)
                _ = StopWorkerObserved(current, run);
        }
    }
    private async Task StopWorkerObserved(IBrokerWorker current, Guid run)
    {
        await Task.Yield(); // Never perform even private channel I/O on the owner pipe/control lock.
        try
        {
            await current.SendStopAsync(run);
        }
        catch
        {
            lock (sync)
            if (state.State != ExperimentalRunState.Unknown)
                Change(state with
                {
                    State = ExperimentalRunState.Unknown,
                    ReasonCode = "stop_channel_unknown"
                });
        }
    }
    private async Task<T> ObserveOriginal<T>(Guid run, string phase, Func<Task<T>> begin)
    {
        void Progress(string suffix)
        {
            lock (sync)
            {
                if (state.RunId != run || state.State is not (ExperimentalRunState.Starting or ExperimentalRunState.Stopping))
                    return;
                try
                {
                    Change(state with
                    {
                        ReasonCode = phase + suffix
                    });
                }
                catch (Exception) { /* Change quarantines failed persistence; still retain the original task. */ }
            }
        }
        Progress("_pending");
        lock (sync)
        {
            // Failed progress persistence must not authorize the next active preparation step.
            // Passive original observation and evidence-backed owned cleanup remain retained.
            if (state.State == ExperimentalRunState.Unknown && (phase is "driver_load" or "worker_launch" or "worker_authorize"))
                throw new OperationCanceledException("Preparation remains quarantined.");
        }
        Task<T> original = begin();
        if (await Task.WhenAny(original, observationDelay(observationTimeout)) != original)
            Progress("_slow");
        T result;
        try
        {
            result = await original;
        } // Observation threshold is not a failure/cancellation deadline.
        catch (OperationCanceledException)
        {
            throw;
        } // Preserve caller Stop/prelaunch cancellation.
        catch
        {
            lock (sync)
                if (state.RunId == run && state.State != ExperimentalRunState.Unknown)
                    try
                    {
                        Unknown(phase + "_failed");
                    }
                    catch (Exception) { }
            throw;
        }
        Progress("_completed");
        return result;
    }
    private async Task RunAsync(BrokerWorkerStart start, CancellationToken stopBeforeLaunch)
    {
        IBrokerWorker? current = null;
        try
        {
            lock (sync)
            {
                if (stopBeforeLaunch.IsCancellationRequested || shuttingDown || state.State == ExperimentalRunState.Stopping)
                {
                    if (state.State != ExperimentalRunState.Unknown)
                        Change(state with
                        {
                            State = ExperimentalRunState.Stopped,
                            ReasonCode = "stopped_before_native_dispatch"
                        });
                    return;
                }
            }
            await ObserveOriginal(start.RunId, "driver_load", () => Task.Run(async () =>
            {
                await runtime.LoadFreshDriverAsync();
                return true;
            }));
            lock (sync)
                if (state.State == ExperimentalRunState.Unknown)
                    return;
            if (stopBeforeLaunch.IsCancellationRequested)
            {
                await FinishOwnedDriverWithoutWorker(start.RunId);
                return;
            }
            try
            {
                current = await ObserveOriginal(start.RunId, "worker_launch", () => Task.Run(() => runtime.LaunchAsync(start, Observe, stopBeforeLaunch)));
            }
            catch (OperationCanceledException) when (stopBeforeLaunch.IsCancellationRequested)
            {
                lock (sync)
                    if (state.State == ExperimentalRunState.Unknown)
                        return;
                await FinishOwnedDriverWithoutWorker(start.RunId);
                return;
            }
            lock (sync)
            {
                worker = current;
                if (state.State is ExperimentalRunState.Unknown or ExperimentalRunState.Stopping || shuttingDown)
                    _ = StopWorkerObserved(current, start.RunId);
            }
            if (!stopBeforeLaunch.IsCancellationRequested)
            {
                lock (sync)
                    if (state.State == ExperimentalRunState.Unknown)
                        runStop?.Cancel();
                try
                {
                    await ObserveOriginal(start.RunId, "worker_authorize", async () =>
                    {
                        await current.AuthorizeStartAsync(start.RunId, stopBeforeLaunch);
                        return true;
                    });
                }
                catch (OperationCanceledException) when (stopBeforeLaunch.IsCancellationRequested)
                {
                    await StopWorkerObserved(current, start.RunId);
                }
            }
            await ObserveOriginal(start.RunId, "worker_observation", async () =>
            {
                await current.FirstObservation;
                return true;
            });
            await current.Completion; // Remain attached to exact original worker even after Unknown.
            lock (sync)
            {
                if (!current.ConfirmedNormalExit)
                {
                    if (state.State != ExperimentalRunState.Unknown)
                        Unknown("worker_exit_unconfirmed");
                    return;
                }
                if (state.State != ExperimentalRunState.Unknown)
                    Change(state with
                    {
                        State = ExperimentalRunState.Stopping,
                        ReasonCode = "worker_exit_confirmed"
                    });
            }
            // A trusted terminal + actual original exit proves cleanup eligibility even when a
            // separate real error keeps public state quarantined. Never replay or clear that error.
            await ObserveOriginal(start.RunId, "driver_unload", () => Task.Run(async () =>
            {
                await runtime.UnloadOwnedDriverAsync();
                return true;
            }));
            lock (sync)
                if (state.State != ExperimentalRunState.Unknown)
                    Change(state with
                    {
                        State = ExperimentalRunState.Stopped,
                        ReasonCode = "normal_worker_exit_driver_stopped"
                    });
        }
        catch (Exception)
        {
            lock (sync)
            {
                if (state.State != ExperimentalRunState.Unknown)
                    try
                    {
                        Unknown("runtime_failure_unknown");
                    }
                    catch (Exception) { }
            }
        }
        finally
        {
            if (current is not null)
            {
                try
                {
                    await current.DisposeAsync();
                } // Never releases a still-running original process.
                catch
                {
                    lock (sync)
                    {
                        try
                        {
                            Unknown("worker_dispose_unknown");
                        }
                        catch (Exception) { }
                    }
                }
            }
            lock (sync)
                if (ReferenceEquals(worker, current))
                    worker = null;
        }
    }
    private async Task FinishOwnedDriverWithoutWorker(Guid run)
    {
        await ObserveOriginal(run, "driver_unload", () => Task.Run(async () =>
        {
            await runtime.UnloadOwnedDriverAsync();
            return true;
        }));
        lock (sync)
            if (state.State != ExperimentalRunState.Unknown)
                Change(state with
                {
                    State = ExperimentalRunState.Stopped,
                    ReasonCode = "stopped_before_worker_launch"
                });
    }
    internal async Task ShutdownAsync()
    {
        Task pending;
        lock (sync)
        {
            pending = work; // Capture before any cancellation callback/status persistence can fail.
            shuttingDown = true;
            try
            {
                runStop?.Cancel();
                if (worker is { } current && state.RunId is { } run)
                    _ = StopWorkerObserved(current, run);
                else if (state.State == ExperimentalRunState.Starting)
                    Change(state with
                    {
                        State = ExperimentalRunState.Stopping,
                        ReasonCode = "broker_stopping"
                    });
            }
            catch
            {
                state = state with
                {
                    State = ExperimentalRunState.Unknown,
                    ReasonCode = "shutdown_state_persistence_failed"
                };
            }
        }
        await pending;
    }
    private static ExperimentalResponse Ok(Guid id, object value) => new()
    {
        Version = new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor),
        RequestId = id,
        Success = true,
        Payload = JsonSerializer.SerializeToElement(value, ExperimentalBrokerStore.Json)
    };
    private static ExperimentalResponse Error(Guid id, string code) => new()
    {
        Version = new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor),
        RequestId = id,
        Success = false,
        Error = new(code, "Winflux experimental operation refused; inspect state before retrying.", false)
    };
}
