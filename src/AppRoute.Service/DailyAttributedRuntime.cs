using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed class DailyDriverOpenException(int error) : System.ComponentModel.Win32Exception(error)
{
}

internal readonly record struct AttributedDecision(ExperimentalAction Action, DailyRedirectContext? Context);
internal interface IAttributedBridge : IDisposable
{
    bool Healthy
    {
        get;
    }
    Task Failure
    {
        get;
    }
    bool TryClaim(Socket accepted, out DailyRedirectContext? context);
    void Complete(int port, DailyRedirectContext context);
    void ReplaceProtocolBlocks(ExperimentalDriverPolicy policy);
}

// Owns one original listener/bridge and immutable publication snapshots. The bridge must verify
// owner/process attribution before invoking resolve; a client cannot supply a context here.
internal sealed partial class DailyAttributedRuntime : IDailyAttributedRuntime
{
    private readonly object sync = new();
    private readonly DailyStore store;
    private readonly string ownerSid, selfImage;
    private readonly byte[] sid;
    private readonly DailyRecentConnections recent;
    internal Func<bool> CheckOwnership
    {
        get;
    }
    private readonly Func<int, string, Func<int, string, IPEndPoint, AttributedDecision>, IAttributedBridge> createBridge;
    private readonly Func<string, DriverApplicationId> resolveApplication;
    private readonly Func<ExperimentalHostProcessIdentity> readIdentity;
    private readonly ConcurrentDictionary<SafeSocketHandle, Socket> sockets = new();
    private readonly ConcurrentDictionary<SafeSocketHandle, Task> operations = new();
    private Guid run, instance;
    private ExperimentalHostProcessIdentity identity = new(0, 0);
    private CancellationTokenSource? lifetime;
    private TaskCompletionSource<bool> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TcpListener? listener;
    private SafeSocketHandle? listenerHandle;
    private Task? accept, bridgeFailure;
    private IAttributedBridge? bridge;
    private DailyPublications? maps;
    private Snapshot? active, prepared;
    private volatile bool stopping, failed;
    private bool bridgeDisposed;
    private int? driverOpenError;
    private sealed class Snapshot
    {
        internal readonly DailyPublication Publication;
        internal readonly Dictionary<string, DailyOrdinal> Rules = new(StringComparer.OrdinalIgnoreCase);
        internal Snapshot(DailyPublication publication)
        {
            Publication = publication;
            var enabled = publication.Configuration.Rules.Where(r => r.Enabled).ToArray();
            foreach (var ordinal in publication.Ordinals)
                Rules.TryAdd(enabled[ordinal.Ordinal].Executable, ordinal);
        }
    }
    internal DailyAttributedRuntime(DailyStore store, string ownerSid, DailyRecentConnections recent, Func<bool> checkOwnership,
        Func<int, string, Func<int, string, IPEndPoint, AttributedDecision>, IAttributedBridge> createBridge,
        Func<string, DriverApplicationId>? resolveApplication = null, Func<ExperimentalHostProcessIdentity>? readIdentity = null)
    {
        var owner = new SecurityIdentifier(ownerSid);
        CheckOwnership = checkOwnership ?? throw new ArgumentNullException(nameof(checkOwnership));
        if (owner.Value != ownerSid || !(ownerSid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || ownerSid.StartsWith("S-1-12-1-", StringComparison.Ordinal)))
            throw new InvalidDataException("Individual owner required.");
        this.store = store;
        this.ownerSid = ownerSid;
        this.recent = recent;
        this.createBridge = createBridge ?? throw new ArgumentNullException(nameof(createBridge));
        this.resolveApplication = resolveApplication ?? WindowsDriverApplicationIds.Resolve;
        this.readIdentity = readIdentity ?? ExperimentalHostProcessIdentity.ReadCurrent;
        selfImage = Environment.ProcessPath ?? throw new InvalidDataException("Original image unavailable.");
        sid = new byte[owner.BinaryLength];
        owner.GetBinaryForm(sid, 0);
    }
    public bool IsNativeLinked => true; // Adapter identity; readiness still requires the owned resources below.
    public bool NativeGateVerified
    {
        get
        {
            lock (sync)
            {
                try
                {
                    return !stopping &&
                        !failed && run != Guid.Empty && active is not null && identity == readIdentity() &&
                        bridge?.Healthy == true && bridgeFailure is { IsCompleted: false } && listenerHandle is { IsClosed: false } &&
                        accept is { IsCompleted: false };
                }
                catch
                {
                    return false;
                }
            }
        }
    }
    public bool FormalApplyVerified => NativeGateVerified;
    public Task<bool> Completion
    {
        get
        {
            lock (sync)
                return ended.Task;
        }
    }
    internal bool Fresh
    {
        get
        {
            lock (sync)
                return run == Guid.Empty && bridge is null && listener is null && sockets.IsEmpty && operations.IsEmpty;
        }
    }
    internal bool DriverOpenFailedBeforePublication
    {
        get
        {
            lock (sync)
                return driverOpenError is not null && bridge is null && accept is null && bridgeFailure is null;
        }
    }
    public string? CompletionReason
    {
        get
        {
            lock (sync)
                return driverOpenError is { } error && ended.Task.IsCompletedSuccessfully && ended.Task.Result ? "daily_driver_open_failed_" + error.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        }
    }
    public Task<bool> VerifyStoppedAsync()
    {
        lock (sync)
            return Task.FromResult(run == Guid.Empty ||
                stopping &&
                ended.Task.IsCompletedSuccessfully && ended.Task.Result && bridgeDisposed && operations.IsEmpty &&
                sockets.IsEmpty && (listenerHandle is null ||
                listenerHandle.IsClosed));
    }
    // Validate all enabled applications before accepting Start. Retain these
    // exact identities for this operation, never reopen the files after acceptance.
    private Func<string, DriverApplicationId> ResolveEnabled(DailyConfiguration configuration)
    {
        var applications = new Dictionary<string, DriverApplicationId>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in configuration.Rules)
        {
            if (!rule.Enabled || applications.ContainsKey(rule.Executable))
                continue;
            try
            {
                applications.Add(rule.Executable, resolveApplication(rule.Executable));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or
                UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException or NotSupportedException)
            {
                throw new ExperimentalBrokerException("application_path_unavailable");
            }
        }
        return path => applications[path];
    }
    internal Func<Task<DailyRuntimeIdentity>> PrepareStart(Guid id, long saved, DailyConfiguration configuration, int? duration)
    {
        var resolved = ResolveEnabled(configuration);
        return () => StartResolvedAsync(id, saved, configuration, duration, resolved);
    }
    public Task<DailyRuntimeIdentity> StartAsync(Guid id, long saved, DailyConfiguration configuration, int? duration)
        => PrepareStart(id, saved, configuration, duration)();
    private Task<DailyRuntimeIdentity> StartResolvedAsync(
        Guid id,
        long saved,
        DailyConfiguration configuration,
        int? duration,
        Func<string, DriverApplicationId> resolved)
    {
        lock (sync)
        {
            if (id == Guid.Empty || id == run || !ExperimentalProtocol.IsValidDurationSeconds(duration))
                throw new InvalidOperationException("Invalid new run.");
            if (run != Guid.Empty && (!stopping || !ended.Task.IsCompletedSuccessfully || !ended.Task.Result))
                throw new InvalidOperationException("Original run has not stopped.");
            run = id;
            instance = Guid.NewGuid();
            lifetime = new();
            ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stopping = failed = bridgeDisposed = false;
            driverOpenError = null;
            listener = null;
            listenerHandle = null;
            accept = bridgeFailure = null;
            bridge = null;
            active = prepared = null;
            maps = new(run, instance);
            try
            {
                identity = readIdentity();
                if (identity.ProcessId == 0 || identity.CreationFileTime == 0)
                    throw new InvalidDataException("Original process identity unavailable.");
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                listenerHandle = listener.Server.SafeHandle;
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var first = Create(configuration, saved, 1, port, resolved);
                store.PrepareStart(first.Publication);
                maps.Published(first.Publication);
                Volatile.Write(ref active, first);
                recent.Attach(run, instance);
                var backend = new DailyTcpRelay(maps, run, instance, new WindowsRedirectSocketIo(), Track, recent);
                try
                {
                    bridge = createBridge(port, ownerSid, Resolve) ?? throw new InvalidDataException("No attributed bridge.");
                }
                catch (DailyDriverOpenException error)
                {
                    driverOpenError = error.NativeErrorCode;
                    throw;
                }
                bridge.ReplaceProtocolBlocks(first.Publication.Policy);
                bridgeFailure = bridge.Failure ?? throw new InvalidDataException("No bridge failure observation.");
                accept = AcceptAsync(backend, listener, bridge, lifetime.Token);
                _ = WatchAsync(accept, bridgeFailure, duration, lifetime.Token);
                if (!IsPublished(first.Publication))
                    throw new IOException("Original attributed startup is not healthy.");
                return Task.FromResult(new DailyRuntimeIdentity(run, instance, first.Publication.Token, saved, 1, port));
            }
            catch
            {
                failed = driverOpenError is null;
                _ = StopAsync();
                throw;
            }
        }
    }
    private Snapshot Create(DailyConfiguration configuration, long saved, ulong revision, int port, Func<string, DriverApplicationId> resolved)
        => new(maps!.Prepare(configuration, sid, new(identity.ProcessId, identity.CreationFileTime, checked((ushort)port), 0), saved, revision, resolved));
    private AttributedDecision Resolve(int pid, string path, IPEndPoint destination)
    {
        var snapshot = Volatile.Read(ref active);
        if (stopping || failed || snapshot is null || pid <= 0)
            throw new InvalidDataException("Original attribution unavailable.");
        BrokerInstallation.ValidateLocalPath(path);
        var publication = snapshot.Publication;
        var target = ExperimentalTcpRelay.SnapshotAttributedDestination(new(publication.NativeRevision, checked((uint)pid), destination), publication.NativeRevision);
        if ((uint)pid == identity.ProcessId)
        {
            if (!string.Equals(path, selfImage, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Original service image differs.");
            return new(ExperimentalAction.Direct, null);
        }
        if (!snapshot.Rules.TryGetValue(path, out var rule))
            return new(ExperimentalAction.Direct, null);
        return rule.Action switch
        {
            ExperimentalAction.Direct or ExperimentalAction.Block => new(rule.Action, null),
            ExperimentalAction.Proxy => new(rule.Action, new(publication.Token, publication.NativeRevision, rule.Ordinal, target)),
            _ => throw new InvalidDataException("Unknown rule action.")
        };
    }
    public DailyPublication Prepare(DailyConfiguration configuration, DailyRoutingState before, long saved)
    {
        lock (sync)
        {
            if (!FormalApplyVerified ||
                before.State != ExperimentalRunState.Running || prepared is not null || active is not { } current ||
                before.RunId != run ||
                before.ActivePublicationId != current.Publication.Token ||
                before.NativeRevision != checked((long)current.Publication.NativeRevision) ||
                before.ActiveSavedRevision != current.Publication.SavedRevision ||
                !DailyStore.Bytes(before.ActiveConfiguration).SequenceEqual(DailyStore.Bytes(current.Publication.Configuration)) ||
                saved != checked(before.SavedRevision + 1))
                throw new InvalidOperationException("Original active publication differs.");
            prepared = Create(
                configuration,
                saved,
                checked(current.Publication.NativeRevision + 1),
                ((IPEndPoint)listener!.LocalEndpoint).Port,
                ResolveEnabled(configuration));
            return prepared.Publication;
        }
    }
    public void AbandonPrepared(DailyPublication publication)
    {
        lock (sync)
            if (ReferenceEquals(prepared?.Publication, publication))
            {
                maps!.Rejected(publication);
                prepared = null;
            }
    }
    public Task<DailyPublishOutcome> PublishAsync(DailyPublication publication, DailyRoutingState before, Func<bool> stopRequested)
    {
        // Never call the broker callback while holding sync: Stop enters from the broker lock.
        if (before.State != ExperimentalRunState.Running || stopRequested())
            return Task.FromResult(DailyPublishOutcome.Unknown);
        lock (sync)
        {
            if (!FormalApplyVerified ||
                prepared is not { } candidate || !ReferenceEquals(candidate.Publication, publication) ||
                active is not { } prior || before.RunId != run ||
                before.ActivePublicationId != prior.Publication.Token ||
                before.NativeRevision != checked((long)prior.Publication.NativeRevision) ||
                before.ActiveSavedRevision != prior.Publication.SavedRevision || publication.RunId != run ||
                publication.InstanceId != instance ||
                publication.NativeRevision != prior.Publication.NativeRevision + 1 ||
                publication.SavedRevision != checked(before.SavedRevision + 1))
                return Task.FromResult(DailyPublishOutcome.Unknown);
            try
            {
                bridge!.ReplaceProtocolBlocks(candidate.Publication.Policy);
                if (!FormalApplyVerified)
                    throw new IOException("Original protocol policy replacement is not healthy.");
                maps!.Published(publication);
                Volatile.Write(ref active, candidate);
                prepared = null;
                return Task.FromResult(IsPublished(publication) ? DailyPublishOutcome.Observed : DailyPublishOutcome.Unknown);
            }
            catch
            {
                failed = true;
                recent.Unavailable();
                _ = StopAsync();
                return Task.FromResult(DailyPublishOutcome.Unknown);
            }
        }
    }
    public bool IsPublished(DailyPublication publication)
    {
        lock (sync)
            return FormalApplyVerified && ReferenceEquals(active?.Publication, publication) && publication.RunId == run && publication.InstanceId == instance;
    }
    private void Track(Socket socket)
    {
        lock (sync)
        {
            if (stopping)
            {
                socket.Dispose();
                throw new OperationCanceledException();
            }
            if (!sockets.TryAdd(socket.SafeHandle, socket))
                throw new InvalidDataException("Socket already owned.");
        }
    }
    private async Task AcceptAsync(DailyTcpRelay backend, TcpListener original, IAttributedBridge source, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var socket = await original.AcceptSocketAsync(token);
                DailyRedirectContext? context = null;
                int port = 0;
                SafeSocketHandle handle = socket.SafeHandle;
                try
                {
                    Track(socket);
                    if (!source.TryClaim(socket, out context) || context is null)
                    {
                        socket.Dispose();
                        PruneSockets();
                        continue;
                    }
                    port = ((IPEndPoint)socket.RemoteEndPoint!).Port;
                    var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!operations.TryAdd(handle, retired.Task))
                        throw new InvalidDataException("Relay already owned.");
                    _ = RetireAsync(backend, socket, handle, source, port, context, token, retired);
                }
                catch
                {
                    socket.Dispose();
                    PruneSockets();
                    if (context is not null)
                        try
                        {
                            source.Complete(port, context);
                        }
                        catch
                        {
                            failed = true;
                            _ = StopAsync();
                        }
                    // Missing/invalid single-connection attribution is not listener failure.
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
    }
    private async Task RetireAsync(
        DailyTcpRelay backend,
        Socket socket,
        SafeSocketHandle handle,
        IAttributedBridge source,
        int port,
        DailyRedirectContext context,
        CancellationToken token,
        TaskCompletionSource retired)
    {
        try
        {
            await backend.RelayAttributedAsync(socket, context, token);
        }
        catch { /* Ordinary connect/handshake/session failure affects only this connection. */ }
        finally
        {
            if (!handle.IsClosed)
            {
                socket.Dispose();
                failed = true;
                _ = StopAsync();
            }
            try
            {
                source.Complete(port, context);
            }
            catch
            {
                failed = true;
                _ = StopAsync();
            }
            PruneSockets();
            operations.TryRemove(handle, out _);
            retired.TrySetResult();
        }
    }
    private void PruneSockets()
    {
        foreach (var pair in sockets)
            if (pair.Key.IsClosed)
                sockets.TryRemove(pair.Key, out _);
    }
    private async Task WatchAsync(Task originalAccept, Task failure, int? duration, CancellationToken token)
    {
        var timer = Task.Delay(duration is { } seconds ? TimeSpan.FromSeconds(seconds) : Timeout.InfiniteTimeSpan, token);
        var first = await Task.WhenAny(originalAccept, failure, timer);
        if (token.IsCancellationRequested)
            return;
        if (first != timer)
        {
            failed = true;
            recent.Unavailable();
            if (first.IsFaulted)
                _ = first.Exception;
        }
        _ = StopAsync();
    }
    public Task<bool> StopAsync()
    {
        lock (sync)
        {
            if (run == Guid.Empty)
                return Task.FromResult(true);
            if (!stopping)
            {
                stopping = true;
                _ = Task.Run(CloseAsync);
            }
            return ended.Task;
        }
    }
    private async Task CloseAsync()
    {
        bool clean = false;
        try
        {
            lifetime!.Cancel();
            listener?.Stop();
            foreach (var socket in sockets.Values)
                socket.Dispose();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            if (accept is not null)
                await accept.WaitAsync(deadline.Token);
            await Task.WhenAll(operations.Values).WaitAsync(deadline.Token);
            PruneSockets();
            bridge?.Dispose();
            bridgeDisposed = true;
            clean = !failed && bridge?.Healthy != true && bridgeFailure?.IsCompleted != true && operations.IsEmpty && sockets.IsEmpty && (listenerHandle is null || listenerHandle.IsClosed) &&
                (driverOpenError is null || bridge is null && accept is null && bridgeFailure is null);
        }
        catch
        {
            failed = true;
        }
        finally
        {
            if (!bridgeDisposed)
                try
                {
                    bridge?.Dispose();
                    bridgeDisposed = true;
                }
                catch
                {
                    failed = true;
                }
            clean = clean && !failed && bridgeDisposed;
            if (clean)
            {
                maps?.EndRun();
                recent.Detach(run, instance);
                lifetime?.Dispose();
            }
            else
                recent.Unavailable();
            ended.TrySetResult(clean);
        }
    }
}
