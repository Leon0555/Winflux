using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed record WorkerCommand(string Kind, Guid RunId, int? DurationSeconds, ExperimentalConfiguration? Configuration);
internal sealed record PrivateWorkerRun(string Schema, Guid RunId, uint BrokerProcessId, ulong BrokerCreationFileTime, int? DurationSeconds, ExperimentalConfiguration Configuration,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] WorkerStartupFailure? StartupFailure = null);
internal static class BrokerPrivateFrames
{
    internal static async Task<T> ReadAsync<T>(Stream input, CancellationToken stop = default)
    {
        byte[] body = await WireProtocol.ReadFrameAsync(input, stop);
        return ExperimentalProtocol.Parse<T>(body);
    }
    internal static BrokerWorkerObservation ParseObservation(byte[] body)
    {
        using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        using var copy = new MemoryStream();
        System.Text.Json.JsonElement? capture = null;
        bool seen = false;
        using (var writer = new Utf8JsonWriter(copy))
        {
            writer.WriteStartObject();
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Name == "capture")
                {
                    capture = !seen &&
                        Encoding.UTF8.GetByteCount(property.Value.GetRawText()) <= DailyRelayCapture.MaximumBytes ? property.Value.Clone() : JsonSerializer.SerializeToElement<object?>(null);
                    seen = true;
                }
                else
                    property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return ExperimentalProtocol.Parse<BrokerWorkerObservation>(copy.ToArray()) with
        {
            Capture = capture
        };
    }
    internal static async Task WriteAsync<T>(Stream output, T value)
    {
        await WriteBodyAsync(output, JsonSerializer.SerializeToUtf8Bytes(value, ExperimentalBrokerStore.Json));
    }
    internal static async Task WriteBodyAsync(Stream output, byte[] body)
    {
        if (body.Length is 0 or > ExperimentalProtocol.MaximumFrameBytes)
            throw new InvalidDataException("Private frame bound exceeded.");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)body.Length);
        await output.WriteAsync(header);
        await output.WriteAsync(body);
        await output.FlushAsync();
    }
}

internal static class ManagedExperimentalWorker
{
    internal static async Task<int> RunAsync(string runPath)
    {
        var install = BrokerInstallation.LoadCurrent();
        using var maintenance = InstallationMaintenanceLease.Enter(install);
        using var marker = new Mutex(false, install.WorkerMutex, out bool fresh);
        if (!fresh)
            throw new InvalidOperationException("Unknown existing worker; no adoption.");
        Stream input = Console.OpenStandardInput(), output = Console.OpenStandardOutput();
        BrokerInstallation.ValidateLocalPath(runPath);
        if (!Path.GetDirectoryName(runPath)!.Equals(install.DataDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Run file outside fixed protected directory.");
        BrokerInstallation.AssertProtected(runPath, false, false);
        var start = ExperimentalProtocol.Parse<PrivateWorkerRun>(BrokerInstallation.ReadBounded(runPath));
        if (start.Schema != "Winflux.Experimental.PrivateRun.v1" || Path.GetFileName(runPath) != $"run-{start.RunId:D}.json" || start.RunId == Guid.Empty || !ExperimentalProtocol.IsValidDurationSeconds(start.DurationSeconds) ||
            ExperimentalValidation.ValidateConfiguration(start.Configuration).Count != 0)
            throw new InvalidDataException("Invalid private start.");
        using (var broker = Process.GetProcessById(checked((int)start.BrokerProcessId)))
        using (var service = BrokerWindowsServices.Open(BrokerInstallation.ServiceName, 1 | 4))
        {
            BrokerWindowsServices.VerifyConfig(
                service,
                16,
                $"\"{install.Image}\" {BrokerInstallation.ServiceMode} \"{Path.Combine(install.Root, "owner-config.json")}\"",
                "LocalSystem");
            if (!BrokerProcessTrust.IsFixedSystemProcess(broker, install.Image) ||
                (ulong)broker.StartTime.ToFileTimeUtc() != start.BrokerCreationFileTime || BrokerWindowsServices.Query(service).ProcessId != start.BrokerProcessId)
                throw new InvalidDataException("Original trusted broker process identity lost.");
        }
        using var stop = ExperimentalHostCli.CreateStopSource(start.DurationSeconds);
        // No native policy work before the original broker has retained/verified this process.
        await ReadStartAuthorizationAsync(input, start.RunId, stop.Token);
        var diagnostic = new WorkerStartupDiagnostic();
        ExperimentalHostPlan plan;
        try
        {
            plan = diagnostic.Run(WorkerStartupPhase.ApplicationIdentity, () => ToPlan(start.Configuration!, install.OwnerSid));
        }
        catch
        {
            // Previously the same failure surfaced as EOF/Unknown. Keep the original exception/exit;
            // send only a bounded private diagnostic before the ordinary observer takes that path.
            try
            {
                await BrokerPrivateFrames.WriteAsync(output, new BrokerWorkerObservation("unknown", start.RunId, null, false, false, true, true, diagnostic.Failure));
            }
            catch (Exception) { }
            throw;
        }
        var host = diagnostic.Run(
            WorkerStartupPhase.Preparation,
            () => new ExperimentalIpv4Host(plan, () => WindowsExperimentalDriverDevice.OpenForIsolatedTesting(true)));
        return await RunHostAsync(host, start.RunId, input, output, stop, diagnostic, false);
    }
    internal static async Task<int> RunDailyAsync(string runPath)
    {
        var install = BrokerInstallation.LoadCurrent();
        using var maintenance = InstallationMaintenanceLease.Enter(install);
        using var marker = new Mutex(false, install.WorkerMutex, out bool fresh);
        if (!fresh)
            throw new IOException("Unknown original worker.");
        BrokerInstallation.ValidateLocalPath(runPath);
        if (!string.Equals(Path.GetDirectoryName(runPath), install.DataDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        BrokerInstallation.AssertProtected(runPath, false, false);
        var start = DailyStore.Parse<DailyPrivateRun>(BrokerInstallation.ReadBounded(runPath));
        if (start.Schema != "Winflux.Daily.PrivateRun.v1" ||
            start.RunId == Guid.Empty || start.InstanceId == Guid.Empty || start.SavedRevision < 1 ||
            Path.GetFileName(runPath) != $"run-{start.RunId:D}.json" ||
            !ExperimentalProtocol.IsValidDurationSeconds(start.DurationSeconds) ||
            DailyRoutingValidation.Validate(start.Configuration).Count != 0)
            throw new InvalidDataException();
        using (var broker = Process.GetProcessById(checked((int)start.BrokerProcessId)))
        using (var service = BrokerWindowsServices.Open(BrokerInstallation.ServiceName, 1 | 4))
        {
            BrokerWindowsServices.VerifyConfig(
                service,
                16,
                $"\"{install.Image}\" {DailyModes.Service} \"{Path.Combine(install.Root, "owner-config.json")}\"",
                "LocalSystem");
            if (!BrokerProcessTrust.IsFixedSystemProcess(broker, install.Image) ||
                (ulong)broker.StartTime.ToFileTimeUtc() != start.BrokerCreationFileTime ||
                BrokerWindowsServices.Query(service).ProcessId != start.BrokerProcessId)
                throw new InvalidDataException("Original daily broker identity lost.");
        }
        using var stop = ExperimentalHostCli.CreateStopSource(start.DurationSeconds);
        Stream input = Console.OpenStandardInput(), output = Console.OpenStandardOutput();
        await ReadStartAuthorizationAsync(input, start.RunId, stop.Token);
        string database = Path.Combine(install.DataDirectory, "experiment.db");
        BrokerInstallation.AssertProtected(database, false, false);
        var host = new ExperimentalIpv4Host(
            new DailyHostStart(
            start.RunId,
            start.InstanceId,
            start.SavedRevision,
            start.Configuration,
            install.OwnerSid,
            new DailyStore(database, install.OwnerSid),
            WindowsDriverApplicationIds.Resolve,
            Capture: new(start.RunId, start.InstanceId)),
            () => WindowsExperimentalDriverDevice.OpenDaily(true));
        return await RunHostAsync(host, start.RunId, input, output, stop, new WorkerStartupDiagnostic(), true);
    }
    internal static async Task<int> RunHostAsync(
        ExperimentalIpv4Host host,
        Guid runId,
        Stream input,
        Stream output,
        CancellationTokenSource stop,
        WorkerStartupDiagnostic diagnostic,
        bool daily)
    {
        host.StartupDiagnostic = diagnostic;
        using var send = new SemaphoreSlim(1, 1);
        int unknown = 0;
        async Task Emit(string kind, bool normal = false)
        {
            if (kind == "unknown" && Interlocked.Exchange(ref unknown, 1) != 0)
                return;
            await send.WaitAsync();
            try
            {
                var current = host.DailyCurrent; // Atomic publication/native snapshot, never mixed generations.
                var native = daily ? current?.Native : host.NativeObservation;
                long? observed = native?.Revision is > 0 and <= long.MaxValue ? (long)native.Revision : null;
                var publication = current?.Publication ?? host.DailyPublication;
                bool gateOpen = host.RelayGateOpen;
                if (kind == "ready" && (!gateOpen || daily && host.DailyPublicationPending))
                    return;
                var record = new BrokerWorkerObservation(
                    kind,
                    runId,
                    observed,
                    gateOpen,
                    normal,
                    host.OpenSocketCount == 0,
                    kind == "unknown",
                    kind == "unknown" ? diagnostic.Failure : null,
                    publication is { } p ? new DailyWorkerEvidence(p.InstanceId, p.Token, p.SavedRevision, host.ListenerEndpoint!.Port, native?.Capabilities) : null,
                    daily ? host.Capture?.Encode(kind != "ready") : null);
                await BrokerPrivateFrames.WriteAsync(output, record);
            }
            catch (IOException)
            {
                stop.Cancel();
                host.RequestStop();
            }
            finally
            {
                send.Release();
            }
        }
        async Task Reply(DailyPublishReply value)
        {
            await send.WaitAsync();
            try
            {
                await BrokerPrivateFrames.WriteAsync(output, value);
            }
            finally
            {
                send.Release();
            }
        }
        var commands = daily ? new DailyWorkerCommandReader(runId, host.QueueDailyPublication, Reply, () =>
        {
            stop.Cancel();
            host.RequestStop();
        }, () => Emit("unknown")) : null;
        Task stopReader = commands is not null ? commands.RunAsync(input) : ReadCooperativeStopAsync(input, runId, () =>
        {
            stop.Cancel();
            host.RequestStop();
        }, () => Emit("unknown"));
        var error = new WorkerErrorWriter(() =>
        {
            stop.Cancel();
            host.RequestStop();
            _ = Emit("unknown");
        });
        Task<int> run = ExperimentalHostCli.RunHostAsync(host, stop.Token, TextWriter.Null, error);
        Task first = await Task.WhenAny(host.Ready, run);
        if (first == host.Ready && host.Ready.IsCompletedSuccessfully && host.RelayGateOpen && !stop.IsCancellationRequested)
            await Emit("ready");
        Task heartbeat = daily ? Task.Run(async () =>
        {
            while (!run.IsCompleted)
            {
                await Task.Delay(1000);
                if (!run.IsCompleted && host.RelayGateOpen)
                    await Emit("ready");
            }
        }) : Task.CompletedTask;
        int exit = await run; // Retains pending native call and original process indefinitely if necessary.
        await heartbeat;
        if (commands is not null)
            try
            {
                await commands.DrainAsync();
            }
            catch
            {
                Interlocked.Exchange(ref unknown, 1);
            }
        bool normal = exit == 0 && unknown == 0 && host.NativeStopConfirmed && host.NativeResourcesReleased && host.OpenSocketCount == 0;
        await Emit(normal ? "terminal" : "unknown", normal);
        // The worker never waits for further commands after real completion. The broker closes
        // stdin once it sees terminal; no device buffers/handles remain when returning normally.
        _ = stopReader.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        return normal ? 0 : 1;
    }
    internal static ExperimentalHostPlan ToPlan(ExperimentalConfiguration config, string owner, Func<string, DriverApplicationId>? resolve = null)
    {
        if (ExperimentalValidation.ValidateConfiguration(config).Count != 0)
            throw new InvalidDataException();
        resolve ??= WindowsDriverApplicationIds.Resolve;
        byte[] sid = new byte[new SecurityIdentifier(owner).BinaryLength];
        new SecurityIdentifier(owner).GetBinaryForm(sid, 0);
        var rules = config.Rules.Select(rule => new ExperimentalDriverRule(rule.Action switch
        {
            ExperimentalAction.Proxy => DriverRuleAction.Proxy,
            ExperimentalAction.Direct => DriverRuleAction.Direct,
            ExperimentalAction.Block => DriverRuleAction.Block,
            _ => throw new InvalidDataException()
        }, resolve(rule.Executable))).ToArray();
        var kind = config.Proxy.Kind switch
        {
            ExperimentalProxyKind.Socks5 => ProxyKind.Socks5,
            ExperimentalProxyKind.HttpConnect => ProxyKind.HttpConnect,
            _ => throw new InvalidDataException()
        };
        return new(
            sid,
            rules,
            new Proxy
            {
                Id = Guid.NewGuid(),
                Name = "Winflux managed experiment",
                Kind = kind,
                Host = config.Proxy.Ipv4,
                Port = config.Proxy.Port
            });
    }
    internal static async Task ReadStartAuthorizationAsync(Stream input, Guid run, CancellationToken stop)
    {
        var release = await BrokerPrivateFrames.ReadAsync<WorkerCommand>(input, stop);
        if (run == Guid.Empty || release.Kind != "start" || release.RunId != run || release.DurationSeconds is not null || release.Configuration is not null)
            throw new InvalidDataException("Managed worker start was not authorized on its private channel.");
    }
    internal static async Task ReadCooperativeStopAsync(Stream input, Guid run, Action stop, Func<Task> unknown)
    {
        try
        {
            var command = await BrokerPrivateFrames.ReadAsync<WorkerCommand>(input);
            if (command.Kind != "stop" || command.RunId != run || command.Configuration is not null || command.DurationSeconds is not null)
                await unknown();
        }
        catch (EndOfStreamException) { /* EOF revokes socket/gate access; it never cancels native buffers. */ }
        catch (Exception)
        {
            await unknown();
        }
        finally
        {
            stop();
        }
    }
    private sealed class WorkerErrorWriter(Action uncertain) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value)
        {
            if (value is not null)
                uncertain();
        }
    }
}

internal sealed class ManagedBrokerWorker : IBrokerWorker, IDailyPublicationWorker
{
    private readonly Process process;
    private readonly Guid run;
    private readonly string runPath;
    private readonly bool trusted;
    private readonly bool daily;
    private readonly DailyStopTrace? stopDiagnostic;
    private readonly SemaphoreSlim inputLock = new(1, 1);
    private readonly DailyWorkerReplyRouter replies;
    private int readySeen, stopSent;
    public bool ConfirmedNormalExit
    {
        get; private set;
    }
    public bool ConfirmedProcessExit
    {
        get; private set;
    }
    public Task Completion
    {
        get;
    }
    private readonly TaskCompletionSource firstObservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task FirstObservation => firstObservation.Task;
    private ManagedBrokerWorker(
        Process process,
        Guid run,
        string runPath,
        Action<BrokerWorkerObservation> observe,
        bool daily = false,
        DailyStopTrace? stopDiagnostic = null)
    {
        this.replies = new(run);
        this.stopDiagnostic = stopDiagnostic;
        this.daily = daily;
        this.process = process;
        this.run = run;
        this.runPath = runPath;
        trusted = BrokerProcessTrust.IsFixedSystemProcess(process, process.StartInfo.FileName);
        Completion = Monitor(observe);
    }
    internal static async Task<IBrokerWorker> Launch(
        BrokerInstallation install,
        BrokerWorkerStart start,
        Action<BrokerWorkerObservation> observe,
        CancellationToken beforeLaunch)
    {
        DriverDeviceAuthorization.AssertCurrent(true);
        // Revalidate protected image/manifest immediately before launch. Never execute rule paths.
        BrokerInstallation.LoadCurrent();
        beforeLaunch.ThrowIfCancellationRequested();
        var identity = ExperimentalHostProcessIdentity.ReadCurrent();
        string runPath = Path.Combine(install.DataDirectory, $"run-{start.RunId:D}.json");
        using (var file = new FileStream(runPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var record = new PrivateWorkerRun(
                "Winflux.Experimental.PrivateRun.v1", start.RunId, identity.ProcessId, identity.CreationFileTime,
                start.DurationSeconds, start.Configuration);
            file.Write(JsonSerializer.SerializeToUtf8Bytes(record, ExperimentalBrokerStore.Json));
            file.Flush(true);
        }
        BrokerInstallation.AssertProtected(runPath, false, false);
        var info = new ProcessStartInfo(install.Image)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = install.Root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add(BrokerInstallation.WorkerMode);
        info.ArgumentList.Add(runPath);
        info.Environment.Clear();
        info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        info.Environment["WINDIR"] = info.Environment["SystemRoot"];
        info.Environment["PATH"] = Environment.SystemDirectory;
        if (beforeLaunch.IsCancellationRequested)
        {
            File.Delete(runPath);
            beforeLaunch.ThrowIfCancellationRequested();
        }
        var process = Process.Start(info) ?? throw new IOException("Fixed worker failed to start.");
        await Task.CompletedTask;
        return new ManagedBrokerWorker(process, start.RunId, runPath, observe);
    }
    internal static Task<IBrokerWorker> LaunchDaily(
        BrokerInstallation install,
        DailyPrivateRun start,
        Action<BrokerWorkerObservation> observe,
        CancellationToken beforeLaunch,
        DailyStopTrace? stopDiagnostic = null)
    {
        DriverDeviceAuthorization.AssertCurrent(true);
        BrokerInstallation.LoadCurrent();
        beforeLaunch.ThrowIfCancellationRequested();
        string runPath = Path.Combine(install.DataDirectory, $"run-{start.RunId:D}.json");
        using (var file = new FileStream(runPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(DailyStore.Bytes(start));
            file.Flush(true);
        }
        BrokerInstallation.AssertProtected(runPath, false, false);
        var info = new ProcessStartInfo(install.Image)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = install.Root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add(DailyModes.Worker);
        info.ArgumentList.Add(runPath);
        info.Environment.Clear();
        info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        info.Environment["WINDIR"] = info.Environment["SystemRoot"];
        info.Environment["PATH"] = Environment.SystemDirectory;
        if (beforeLaunch.IsCancellationRequested)
        {
            File.Delete(runPath);
            beforeLaunch.ThrowIfCancellationRequested();
        }
        var process = Process.Start(info) ?? throw new IOException("Fixed daily worker failed to launch.");
        return Task.FromResult<IBrokerWorker>(new ManagedBrokerWorker(process, start.RunId, runPath, observe, true, stopDiagnostic));
    }
    public async Task SendStopAsync(Guid runId)
    {
        if (runId != run)
            throw new InvalidDataException("Run mismatch.");
        Interlocked.Exchange(ref stopSent, 1);
        await inputLock.WaitAsync();
        try
        {
            if (!process.HasExited)
                await BrokerPrivateFrames.WriteAsync(process.StandardInput.BaseStream, new WorkerCommand("stop", run, null, null));
        }
        finally
        {
            inputLock.Release();
        }
    }
    public async Task AuthorizeStartAsync(Guid runId, CancellationToken beforeLaunch)
    {
        if (runId != run)
            throw new InvalidDataException("Run mismatch.");
        await inputLock.WaitAsync(beforeLaunch);
        try
        {
            beforeLaunch.ThrowIfCancellationRequested();
            await BrokerPrivateFrames.WriteAsync(process.StandardInput.BaseStream, new WorkerCommand("start", run, null, null));
        }
        finally
        {
            inputLock.Release();
        }
    }
    public ExperimentalHostProcessIdentity OriginalIdentity => trusted && !process.HasExited ? new(checked((uint)process.Id), checked((ulong)process.StartTime.ToFileTimeUtc())) : throw new InvalidOperationException("Original worker unavailable.");
    public async Task<DailyPublishReply> SendPublicationAsync(byte[] body, TimeSpan observationLimit)
    {
        if (observationLimit <= TimeSpan.Zero || observationLimit > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(observationLimit));
        if (!daily ||
            !trusted || Completion.IsCompleted || !FirstObservation.IsCompletedSuccessfully ||
            Volatile.Read(ref readySeen) != 1 || Volatile.Read(ref stopSent) != 0)
            throw new InvalidOperationException("Original Daily worker unavailable.");
        Task<DailyPublishReply> original;
        await inputLock.WaitAsync();
        try
        {
            if (Volatile.Read(ref stopSent) != 0)
                throw new InvalidOperationException("Original worker Stop latched.");
            original = replies.Register(body, out bool fresh);
            if (fresh)
                try
                {
                    await BrokerPrivateFrames.WriteBodyAsync(process.StandardInput.BaseStream, body);
                }
                catch
                {
                    replies.Close();
                    throw;
                }
        }
        finally
        {
            inputLock.Release();
        }
        try
        {
            return await original.WaitAsync(observationLimit);
        }
        catch (TimeoutException)
        {
            return DailyWorkerPublication.Reply(DailyWorkerPublication.ParseCommand(body), "Pending");
        }
    }
    private async Task Monitor(Action<BrokerWorkerObservation> observe)
    {
        WorkerStartupFailure? startupFailure = null;
        void Publish(BrokerWorkerObservation message)
        {
            Volatile.Write(ref readySeen, message.Kind == "ready" ? 1 : 0);
            if (message.StartupFailure is { } value)
                Interlocked.CompareExchange(ref startupFailure, value, null);
            observe(message);
        }
        int stderrFailure = 0;
        Task stderr = Task.Run(async () =>
        {
            try
            {
                char[] buffer = new char[512];
                while (await process.StandardError.ReadAsync(buffer) != 0)
                {
                }
            }
            catch (Exception error)
            {
                Interlocked.Exchange(ref stderrFailure, 1);
                stopDiagnostic?.Record(DailyStopPhase.WorkerStderr, DailyStopResult.Fail, error: error);
            }
        });
        async Task<int> WaitOriginal()
        {
            while (true)
            {
                try
                {
                    await process.WaitForExitAsync();
                    if (process.HasExited)
                    {
                        ConfirmedProcessExit = trusted;
                        await stderr;
                        stopDiagnostic?.Record(DailyStopPhase.WorkerStderr, stderrFailure == 0 ? DailyStopResult.Yes : DailyStopResult.No, stderrFailure);
                        stopDiagnostic?.Record(DailyStopPhase.WorkerProcessExit, DailyStopResult.Observed, process.ExitCode);
                        // No diagnostic file I/O before the original worker actually exits.
                        // Unknown retains the existing run intent; no new artifact/cleanup path.
                        if (startupFailure is { } value)
                            try
                            {
                                WorkerStartupDiagnostic.Preserve(runPath, run, value);
                            }
                            catch (Exception) { }
                        return stderrFailure == 0 ? process.ExitCode : 1;
                    }
                }
                catch (Exception error)
                {
                    stopDiagnostic?.Record(DailyStopPhase.WorkerProcessExit, DailyStopResult.Fail, error: error);
                    try
                    {
                        observe(new("unknown", run, null, false, false, false, true));
                    }
                    catch (Exception) { }
                }
                await Task.Delay(1000); // No proven exit: retain handle/process, never signal completion.
            }
        }
        ConfirmedNormalExit = await WorkerObservationPump.RunAsync(run,
            () => daily ? replies.ReadObservationAsync(process.StandardOutput.BaseStream) : BrokerPrivateFrames.ReadAsync<BrokerWorkerObservation>(process.StandardOutput.BaseStream), Publish,
            () =>
            {
                replies.Close();
                process.StandardInput.Close();
            }, WaitOriginal, () => firstObservation.TrySetResult(), trusted, daily, stopDiagnostic);
    }
    internal static void ValidateObservation(BrokerWorkerObservation message, Guid run)
    {
        if (message.StartupFailure is { } value)
        {
            WorkerStartupDiagnostic.Validate(value);
            if (message.Kind != "unknown")
                throw new InvalidDataException("Startup diagnostic is private Unknown evidence only.");
        }
        if (message.RunId != run || run == Guid.Empty || message.Kind is not ("ready" or "terminal" or "unknown") ||
            message.ObservedNativeRevision is <= 0 || message.Kind == "ready" &&
                (!message.GateOpen || message.ControlPending || message.ObservedNativeRevision is null) ||
            message.Kind == "terminal" && (!message.NormalStopConfirmed || !message.SocketsClosed || message.GateOpen || message.ControlPending))
            throw new InvalidDataException("Invalid worker observation.");
    }
    public async ValueTask DisposeAsync()
    {
        await Completion;
        if (ConfirmedNormalExit)
            DailyStopTrace.Call(stopDiagnostic, DailyStopPhase.IntentDelete, () => File.Delete(runPath));
        DailyStopTrace.Call(stopDiagnostic, DailyStopPhase.ProcessDispose, process.Dispose);
        DailyStopTrace.Call(stopDiagnostic, DailyStopPhase.InputLockDispose, inputLock.Dispose);
    }
}
