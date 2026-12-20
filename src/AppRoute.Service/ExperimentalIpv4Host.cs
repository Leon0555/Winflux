using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AppRoute.Contracts;
using System.Security.Principal;

namespace AppRoute.Service;

// Explicit standalone experiment only. Control runs on one dedicated worker; socket shutdown never
// enters its lock. A deadline signals uncertainty but never cancels/releases a synchronous IOCTL.
public sealed class ExperimentalIpv4Host
{
    private readonly ExperimentalHostPlan plan;
    private readonly Func<IExperimentalDriverTransport> openDevice;
    private readonly Func<ExperimentalHostProcessIdentity> readIdentity;
    private readonly IRedirectSocketIo redirectIo;
    private readonly TimeSpan controlDeadline;
    private readonly object gateSync = new();
    private readonly CancellationTokenSource socketsLifetime = new();
    private readonly ManualResetEventSlim stopped = new();
    private readonly ConcurrentDictionary<Socket, byte> sockets = new();
    private readonly ConcurrentDictionary<long, Task> sessions = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Socket? listener;
    private Task? accepts;
    private Task? completion;
    private Exception? failure;
    private int stopping, gate, started, uncertainControl;
    private long nextSession;
    private IPEndPoint? endpoint;
    private ExperimentalDriverReply? nativeObservation;
    private int nativeStopConfirmed, nativeResourcesReleased;
    private DailyHostStart? daily;
    private RoutePublications? publications;
    private volatile DailyWorkerPublication? dailyPublisher;
    private RoutePublication? initialDailyPublication;
    private readonly DailyHostPublicationQueue dailyCommands = new();
    internal RoutePublication? RoutePublication => dailyPublisher?.Current?.Publication ?? initialDailyPublication;
    internal DailyRelayCapture? Capture => daily?.Capture;
    internal DailyPublishedOriginal? DailyCurrent => dailyPublisher?.Current;
    internal bool DailyPublicationPending => dailyCommands.Busy || dailyPublisher?.Quarantined == true;
    internal Task<DailyPublishReply> QueueDailyPublication(byte[] body)
    {
        if (daily is null || !Ready.IsCompletedSuccessfully || Volatile.Read(ref stopping) != 0)
            throw new InvalidOperationException("Original Daily host unavailable.");
        return dailyCommands.Submit(body);
    }
    internal ExperimentalDriverReply? NativeObservation => Volatile.Read(ref nativeObservation);
    internal WorkerStartupDiagnostic? StartupDiagnostic
    {
        get; set;
    }
    private T Startup<T>(WorkerStartupPhase phase, Func<T> action) => StartupDiagnostic is { } diagnostic ? diagnostic.Run(phase, action) : action();
    internal bool NativeStopConfirmed => Volatile.Read(ref nativeStopConfirmed) == 1;
    internal bool NativeResourcesReleased => Volatile.Read(ref nativeResourcesReleased) == 1;
    private ExperimentalDriverReply Record(ExperimentalDriverReply reply)
    {
        Volatile.Write(ref nativeObservation, reply);
        return reply;
    }
    public Task Ready => ready.Task;
    public Task Completion => completion ?? throw new InvalidOperationException("Host has not started.");
    public bool RelayGateOpen => Volatile.Read(ref gate) == 1;
    public bool ControlOutcomeUncertain => Volatile.Read(ref uncertainControl) != 0;
    public IPEndPoint? ListenerEndpoint => endpoint is { } e ? new(e.Address, e.Port) : null;
    public int TrackedSocketCount => sockets.Count;
    public int OpenSocketCount => sockets.Keys.Count(socket => !socket.SafeHandle.IsClosed);

    // Tests supply a fake factory/metadata adapter; production CLI supplies the gated native factory.
    public ExperimentalIpv4Host(ExperimentalHostPlan plan, Func<IExperimentalDriverTransport> openDevice,
        IRedirectSocketIo? redirectIo = null, Func<ExperimentalHostProcessIdentity>? readIdentity = null, TimeSpan? controlDeadline = null)
    {
        this.plan = plan with
        {
            OwnerSid = plan.OwnerSid.ToArray(),
            Rules = plan.Rules.ToArray()
        };
        this.openDevice = openDevice;
        this.redirectIo = redirectIo ?? new WindowsRedirectSocketIo();
        this.readIdentity = readIdentity ?? ExperimentalHostProcessIdentity.ReadCurrent;
        this.controlDeadline = controlDeadline ?? TimeSpan.FromSeconds(10);
        if (this.controlDeadline <= TimeSpan.Zero || this.controlDeadline > TimeSpan.FromMinutes(2))
            throw new ArgumentException("Invalid control deadline.");
        if (plan.Upstream.Kind is not (Contracts.ProxyKind.Socks5 or Contracts.ProxyKind.HttpConnect) || plan.Upstream.SecretId is not null ||
            !IPAddress.TryParse(plan.Upstream.Host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != plan.Upstream.Host || ip.GetAddressBytes()[0] is 0 or >= 224 || plan.Upstream.Port is < 1 or > 65535)
            throw new ArgumentException("Unauthenticated explicit IPv4 SOCKS5/HTTP CONNECT required.");
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Host cannot restart.");
        completion = Task.Factory.StartNew(ControlWorker, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal ExperimentalIpv4Host(DailyHostStart daily, Func<IExperimentalDriverTransport> openDevice,
        IRedirectSocketIo? redirectIo = null, Func<ExperimentalHostProcessIdentity>? readIdentity = null, TimeSpan? controlDeadline = null)
        : this(
            new ExperimentalHostPlan(
            [],
            [],
            new Proxy { Id = Guid.NewGuid(), Name = "Daily lifecycle", Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = 1 }),
            openDevice,
            redirectIo,
            readIdentity,
            controlDeadline)
    {
        this.daily = daily;
    }

    // Nonblocking with respect to device/control locks. All adds race through gateSync and close
    // themselves if shutdown has begun. Never disposes a device handle used by an in-flight IOCTL.
    public void RequestStop()
    {
        dailyPublisher?.RequestStop();
        Socket[] owned;
        lock (gateSync)
        {
            stopping = 1;
            Volatile.Write(ref gate, 0);
            owned = sockets.Keys.ToArray();
        }
        dailyCommands.Close(); // Wake only after the stop latch; never race into a new ownership Query.
        socketsLifetime.Cancel();
        foreach (var socket in owned)
            socket.Dispose();
        stopped.Set();
    }

    private void Fail(Exception exception)
    {
        if (!ready.Task.IsCompletedSuccessfully)
            StartupDiagnostic?.Capture(exception);
        Interlocked.CompareExchange(ref failure, exception, null);
        ready.TrySetException(exception);
        RequestStop();
    }

    private T ControlStep<T>(Func<T> call)
    {
        using var deadline = new Timer(_ =>
        {
            Interlocked.Exchange(ref uncertainControl, 1);
            Fail(new TimeoutException("Control deadline exceeded; original synchronous call is still retained. Supervisor/operator escalation required; do not start a replacement host."));
        }, null, controlDeadline, Timeout.InfiniteTimeSpan);
        T value = call();
        if (ControlOutcomeUncertain)
            throw new IOException("Control returned after its uncertainty deadline; forwarding remains revoked.");
        return value;
    }

    private void CheckRunning()
    {
        if (Volatile.Read(ref stopping) != 0)
            throw new OperationCanceledException("Experimental host stopped.");
    }
    private void CheckOwnedListener(ExperimentalHostProcessIdentity identity)
    {
        if (identity != readIdentity() || identity.ProcessId == 0 || identity.CreationFileTime == 0 || listener is null || listener.SafeHandle.IsClosed ||
            !listener.IsBound || listener.LocalEndPoint is not IPEndPoint bound || !bound.Equals(endpoint))
            throw new IOException("Listener/process ownership lost.");
    }

    private void ControlWorker()
    {
        ExperimentalDriverControlSession? control = null;
        IExperimentalDriverTransport? acquired = null;
        DailyDriverSession? dailyControl = null;
        ulong? knownRevision = null;
        try
        {
            CheckRunning();
            var identity = readIdentity();
            if (identity.ProcessId == 0 || identity.CreationFileTime == 0)
                throw new IOException("Invalid host process identity.");
            listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            Track(listener);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(32);
            endpoint = (IPEndPoint)listener.LocalEndPoint!;
            accepts = AcceptLoop();
            CheckOwnedListener(identity);
            CheckRunning();
            Startup(WorkerStartupPhase.DeviceOpen, () => ControlStep(() =>
            {
                acquired = openDevice();
                return true;
            }));
            if (daily is { } start)
            {
                publications = new(start.RunId, start.InstanceId);
                var owner = new SecurityIdentifier(start.Owner);
                byte[] sid = new byte[owner.BinaryLength];
                owner.GetBinaryForm(sid, 0);
                var dailyCandidate = publications.Prepare(
                    start.Configuration,
                    sid,
                    new(identity.ProcessId, identity.CreationFileTime, checked((ushort)endpoint.Port), 0),
                    start.SavedRevision,
                    1,
                    start.Resolve);
                initialDailyPublication = dailyCandidate;
                start.Store.PrepareStart(dailyCandidate); // Durable full mapping before any Stage dispatch.
                // Validate the unique token/template against this original worker/listener and
                // durable intent. Preparing alone neither resolves contexts nor authorizes IOCTL.
                var preparation = new DailyPreparationBoundary(publications, start.Store, sid, new(identity.ProcessId, identity.CreationFileTime, checked((ushort)endpoint.Port), 0), start.Resolve, () =>
                {
                    CheckRunning();
                    CheckOwnedListener(identity);
                });
                RoutePublication journalCandidate = dailyCandidate;
                dailyControl = new(acquired!, (request, bytes) =>
                {
                    if (request.Command is DriverCommand.Stage or DriverCommand.Activate)
                        start.Store.Journal(journalCandidate.Token, request, bytes);
                });
                var publisher = new DailyWorkerPublication(preparation, publications, dailyControl, () =>
                {
                    CheckRunning();
                    CheckOwnedListener(identity);
                }, candidate => journalCandidate = candidate, () =>
                {
                    lock (gateSync)
                        Volatile.Write(ref gate, 0);
                });
                dailyPublisher = publisher;
                if (Volatile.Read(ref stopping) != 0)
                    publisher.RequestStop();
                var command = new DailyPublishCommand(DailyPublishCommand.CurrentSchema, Guid.NewGuid(), DailyPrepareRequest.From(dailyCandidate));
                var result = ControlStep(() => publisher.Publish(RoutingStore.Bytes(command)).GetAwaiter().GetResult());
                if (result.Outcome != "NativeReadback" || publisher.Current is null)
                    throw new IOException("Initial original-worker publication did not read back.");
                start.Recent?.Attach(start.RunId, start.InstanceId);
                Record(publisher.Current.Native); // Map was armed before Activate, published before gate.
                CheckOwnedListener(identity);
                lock (gateSync)
                {
                    CheckRunning();
                    Volatile.Write(ref gate, 1);
                }
                ready.TrySetResult();
                while (Volatile.Read(ref stopping) == 0)
                {
                    dailyCommands.Wake.WaitOne(TimeSpan.FromSeconds(1));
                    if (Volatile.Read(ref stopping) != 0)
                        break;
                    // Same original dedicated thread/session. Reply deadlines never cancel this call.
                    dailyCommands.Execute(publisher);
                    if (publisher.Current is { } active)
                        Record(active.Native);
                    if (publisher.Quarantined)
                        continue; // Preserve resources; no speculative query/Stop/replay.
                    lock (gateSync)
                    {
                        CheckRunning();
                        CheckOwnedListener(identity);
                    }
                    var pinned = publisher.Current ?? throw new IOException("Missing original publication.");
                    var current = Record(ControlStep(dailyControl.Query));
                    if (current.State != ExperimentalDriverState.Experimental ||
                        current.Revision != pinned.Publication.NativeRevision ||
                        current.ActivePublicationId != pinned.Publication.Token || current.StagedRevision != 0 ||
                        current.StagedPublicationId != Guid.Empty)
                        throw new IOException("Daily active identity lost.");
                }
                goto ExitControl;
            }
            control = new ExperimentalDriverControlSession(acquired!);
            var initial = Startup(WorkerStartupPhase.InitialQuery, () => Record(ControlStep(control.Query)));
            if (initial is not { Revision: 0, StagedRevision: 0, State: ExperimentalDriverState.Idle })
                throw new IOException("First experiment requires a clean Idle driver at revision zero; explicit operator cleanup required.");
            knownRevision = 0;
            CheckRunning();
            CheckOwnedListener(identity);
            const ulong candidate = 1; // Only clean first-start supported; no revision guessing after restart.
            bool proxy = plan.Rules.Any(r => r.Action == DriverRuleAction.Proxy);
            var policy = new ExperimentalDriverPolicy(
                plan.OwnerSid,
                plan.Rules,
                proxy ? new(identity.ProcessId, identity.CreationFileTime, checked((ushort)endpoint.Port), 0) : null);
            Startup(WorkerStartupPhase.Stage, () => Record(ControlStep(() => control.Stage(policy, 0, candidate))));
            CheckRunning();
            CheckOwnedListener(identity);
            Startup(WorkerStartupPhase.Activate, () => Record(ControlStep(() => control.Activate(0, candidate))));
            knownRevision = candidate;
            CheckRunning();
            var readback = Startup(WorkerStartupPhase.ActivationReadback, () => Record(ControlStep(control.Query)));
            if (readback is not { Revision: candidate, StagedRevision: 0, State: ExperimentalDriverState.Experimental })
                throw new IOException("Activation readback does not prove the requested experimental revision.");
            CheckOwnedListener(identity);
            lock (gateSync)
            {
                CheckRunning();
                Volatile.Write(ref gate, 1);
            }
            ready.TrySetResult();
            stopped.Wait();
        ExitControl:
            ;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref stopping) != 0) { }
        catch (Exception e)
        {
            Fail(e);
        }
        finally
        {
            RequestStop();
            // No control lock was needed to close the socket registry before this point.
            if (accepts is not null)
                try
                {
                    accepts.GetAwaiter().GetResult();
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref failure, e, null);
                }
            try
            {
                Task.WhenAll(sessions.Values.ToArray()).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                Interlocked.CompareExchange(ref failure, e, null);
            }
            if (control is not null)
            {
                try
                {
                    // Never consult these locking properties until the worker's own call has returned.
                    var observed = control.LastObservation;
                    if (!ControlOutcomeUncertain && control.UncertainMutation is null && knownRevision is { } revision && observed?.Revision == revision)
                    {
                        Record(ControlStep(() => control.Stop(revision))); // one known-state Stop, no retry
                        Volatile.Write(ref nativeStopConfirmed, 1);
                    }
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref failure, e, null);
                }
                finally
                {
                    control.Dispose();
                    Volatile.Write(ref nativeResourcesReleased, 1);
                } // real completion only
            }
            else if (dailyControl is not null)
            {
                try
                {
                    if (!ControlOutcomeUncertain && RoutePublication is { } p)
                    {
                        Record(ControlStep(() => dailyControl.StopConfirmed(p.NativeRevision, p.Token)));
                        Volatile.Write(ref nativeStopConfirmed, 1);
                    }
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref failure, e, null);
                }
                finally
                {
                    dailyControl.Dispose();
                    Volatile.Write(ref nativeResourcesReleased, 1);
                }
            }
            else
                acquired?.Dispose();
            foreach (var socket in sockets.Keys)
            {
                socket.Dispose();
                sockets.TryRemove(socket, out _);
            }
            if (NativeStopConfirmed && NativeResourcesReleased)
                publications?.EndRun();
            if (daily is { } original)
                original.Recent?.Detach(original.RunId, original.InstanceId);
            if (!ready.Task.IsCompleted)
                ready.TrySetCanceled();
        }
        if (failure is { } error)
            throw new IOException("Experimental host ended unavailable; inspect control outcome before any restart.", error);
    }

    private void Track(Socket socket)
    {
        lock (gateSync)
        {
            if (stopping != 0)
            {
                socket.Dispose();
                throw new OperationCanceledException();
            }
            sockets.TryAdd(socket, 0);
        }
    }

    private async Task AcceptLoop()
    {
        try
        {
            while (true)
            {
                Socket accepted = await listener!.AcceptAsync(socketsLifetime.Token);
                lock (gateSync)
                {
                    if (stopping != 0 || gate == 0 || sessions.Count >= 64)
                    {
                        accepted.Dispose();
                        continue;
                    }
                    Track(accepted);
                    long id = Interlocked.Increment(ref nextSession);
                    Task task = Task.Run(() => RunSession(accepted));
                    sessions.TryAdd(id, task);
                    _ = task.ContinueWith(completed =>
                    {
                        _ = completed.Exception;
                        sessions.TryRemove(id, out _);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            if (Volatile.Read(ref stopping) == 0)
                Fail(e);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    private async Task RunSession(Socket accepted)
    {
        var owned = new List<Socket> { accepted };
        try
        {
            if (daily is { } start)
            {
                await new RoutingTcpRelay(publications!, start.RunId, start.InstanceId, redirectIo, socket =>
                {
                    lock (owned)
                        owned.Add(socket);
                    Track(socket);
                }, start.Recent, start.Capture).RelayAsync(accepted, socketsLifetime.Token);
                return;
            }
            var relay = new ExperimentalTcpRelay(new()
            {
                ExplicitlyEnabled = true,
                Revision = 1,
                Upstream = plan.Upstream
            }, redirectIo,
                socket =>
                {
                    lock (owned)
                        owned.Add(socket);
                    Track(socket);
                });
            await relay.RelayAcceptedAsync(accepted, socketsLifetime.Token);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or SocketException or OperationCanceledException or ObjectDisposedException)
        { /* Connection fails closed. No retry/Direct; ordinary proxy failures do not grant forwarding. */
        }
        catch (Exception e)
        {
            Fail(e);
        }
        finally
        {
            lock (owned)
                foreach (var socket in owned)
                {
                    socket.Dispose();
                    sockets.TryRemove(socket, out _);
                }
        }
    }
}

internal sealed record DailyHostStart(
    Guid RunId,
    Guid InstanceId,
    long SavedRevision,
    DailyConfiguration Configuration,
    string Owner,
    RoutingStore Store,
    Func<string, DriverApplicationId> Resolve,
    RecentConnections? Recent = null,
    DailyRelayCapture? Capture = null);
