using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed record DailyRedirectContext(Guid Token, ulong Revision, uint Ordinal, RedirectedDestination Destination);
internal sealed record DailyRoute(Guid RuleId, DailyUpstream Upstream, string Executable)
{
    internal long Revision { get; init; } = 1;
}
internal sealed record DailyOrdinal(uint Ordinal, Guid RuleId, ExperimentalAction Action, Guid? UpstreamId);
internal sealed class RoutePublication
{
    private readonly byte[] configuration, owner;
    private readonly ExperimentalDriverRule[] rules;
    private readonly DailyRule[] enabled;
    private readonly Dictionary<Guid, DailyUpstream> upstreams;
    internal Guid RunId
    {
        get;
    }
    internal Guid InstanceId
    {
        get;
    }
    internal Guid Token
    {
        get;
    }
    internal ulong NativeRevision
    {
        get;
    }
    internal long SavedRevision
    {
        get;
    }
    private readonly DriverRelayBinding? relay;
    internal DailyConfiguration Configuration => RoutingStore.Parse<DailyConfiguration>(configuration);
    internal ExperimentalDriverPolicy Policy => new(owner.ToArray(), rules.ToArray(), relay);
    internal DailyOrdinal[] Ordinals => enabled.Select((r, i) => new DailyOrdinal((uint)i, r.Id, r.Action, r.UpstreamId)).ToArray();
    internal byte[] StageBytes => DailyDriverWire.Encode(new(DriverCommand.Stage, 1, NativeRevision - 1, NativeRevision, Policy, Token));
    internal RoutePublication(
        Guid run,
        Guid instance,
        Guid token,
        ulong revision,
        long saved,
        DailyConfiguration config,
        byte[] sid,
        DriverRelayBinding? binding,
        Func<string, DriverApplicationId> resolve)
    {
        if (run == Guid.Empty || instance == Guid.Empty || token == Guid.Empty || revision == 0 || saved < 1 || DailyRoutingValidation.Validate(config).Count != 0)
            throw new InvalidDataException("Publication identity/configuration.");
        foreach (var r in config.Rules)
            BrokerInstallation.ValidateLocalPath(r.Executable);
        configuration = RoutingStore.Bytes(config);
        var copy = Configuration;
        enabled = copy.Rules.Where(r => r.Enabled).ToArray();
        if (enabled.Length == 0)
            throw new InvalidDataException("Empty enabled native policy is not supported.");
        upstreams = copy.Upstreams.ToDictionary(p => p.Id);
        owner = sid.ToArray();
        relay = enabled.Any(r => r.Action == ExperimentalAction.Proxy) ? binding : null;
        rules = enabled.Select(r => new ExperimentalDriverRule(
            r.Action switch
            {
                ExperimentalAction.Proxy => DriverRuleAction.Proxy,
                ExperimentalAction.Direct => DriverRuleAction.Direct,
                ExperimentalAction.Block => DriverRuleAction.Block,
                _ => throw new InvalidDataException()
            },
            resolve(r.Executable))).ToArray();
        RunId = run;
        InstanceId = instance;
        Token = token;
        NativeRevision = revision;
        SavedRevision = saved;
        _ = StageBytes; // Validate binary policy/relay binding before it can become an accepted intent.
    }
    internal DailyRoute Resolve(uint ordinal) => ResolveRule(enabled, upstreams, ordinal) with { Revision = checked((long)NativeRevision) };
    internal static DailyRoute ResolveRule(DailyRule[] enabled, IReadOnlyDictionary<Guid, DailyUpstream> upstreams, uint ordinal)
    {
        if (ordinal >= enabled.Length)
            throw new InvalidDataException("Unknown native ordinal.");
        var r = enabled[(int)ordinal];
        if (r.Action != ExperimentalAction.Proxy || r.UpstreamId is not { } id || !upstreams.TryGetValue(id, out var proxy))
            throw new InvalidDataException("Context does not identify a Proxy rule.");
        return new(r.Id, proxy with
        {
        }, r.Executable);
    }
}
internal sealed class RoutePublications(Guid run, Guid instance)
{
    internal const int MaximumSuccessfulAppliesPerRun = 20;
    private readonly object sync = new();
    private readonly Dictionary<Guid, RoutePublication> published = new();
    private readonly HashSet<Guid> used = new();
    private RoutePublication? staged, armed;
    private bool ended;
    internal RoutePublication Prepare(
        DailyConfiguration config,
        byte[] sid,
        DriverRelayBinding? relay,
        long saved,
        ulong revision,
        Func<string, DriverApplicationId> resolve)
    {
        lock (sync)
        {
            if (ended || staged is not null || published.Count >= MaximumSuccessfulAppliesPerRun + 1 || used.Count >= 256)
                throw new InvalidOperationException("Publication capacity/run unavailable.");
            Guid token;
            do
            {
                byte[] bytes = RandomNumberGenerator.GetBytes(16);
                token = DailyDriverWire.ReadToken(bytes);
            } while (token == Guid.Empty || used.Contains(token));
            var value = new RoutePublication(run, instance, token, revision, saved, config, sid, relay, resolve);
            used.Add(token);
            staged = value;
            return value;
        }
    }
    internal void Published(RoutePublication value)
    {
        lock (sync)
        {
            if (ended || !ReferenceEquals(staged, value) || published.ContainsKey(value.Token))
                throw new InvalidDataException();
            published.Add(value.Token, value);
            staged = null;
            armed = null;
        }
    }
    internal void ArmOriginal(RoutePublication value)
    {
        lock (sync)
        {
            if (ended || !ReferenceEquals(staged, value))
                throw new InvalidDataException("Only the original prepared candidate may be armed.");
            armed = value;
        }
    }
    internal RoutePublication ImportPrepared(DailyPrepareRequest request, byte[] sid, DriverRelayBinding relay, Func<string, DriverApplicationId> resolve)
    {
        lock (sync)
        {
            if (ended || request.RunId != run || request.InstanceId != instance)
                throw new InvalidDataException("Original preparation run/instance mismatch.");
            var current = published.Values.OrderByDescending(p => p.NativeRevision).FirstOrDefault();
            if (request.ExpectedNativeRevision != (current?.NativeRevision ?? 0) ||
                request.ExpectedPublicationId != (current?.Token ?? Guid.Empty) ||
                request.NativeRevision != checked(request.ExpectedNativeRevision + 1))
                throw new InvalidDataException("Preparation is not based on the original current publication.");
            if (current is not null && request.SavedRevision <= current.SavedRevision)
                throw new InvalidDataException("Candidate saved revision does not advance the original publication.");
            var value = new RoutePublication(
                run, instance, request.PublicationId, request.NativeRevision, request.SavedRevision,
                request.Configuration, sid, relay, resolve);
            if (request.StageTemplate is null || !value.StageBytes.SequenceEqual(request.StageTemplate))
                throw new InvalidDataException("Preparation differs from exact locally reconstructed Stage template.");
            if (staged is not null)
            {
                if (staged.Token != value.Token ||
                    staged.NativeRevision != value.NativeRevision || staged.SavedRevision != value.SavedRevision ||
                    !staged.StageBytes.SequenceEqual(value.StageBytes) ||
                    !RoutingStore.Bytes(staged.Configuration).SequenceEqual(RoutingStore.Bytes(value.Configuration)))
                    throw new InvalidDataException("Different candidate already prepared.");
                return staged; // Exact duplicate only; does not spend a second token or publish.
            }
            if (published.Count >= MaximumSuccessfulAppliesPerRun + 1 || used.Count >= 256 || used.Contains(value.Token))
                throw new InvalidOperationException("Preparation capacity/token unavailable.");
            used.Add(value.Token);
            staged = value;
            return value;
        }
    }
    internal void Rejected(RoutePublication value)
    {
        lock (sync)
        {
            if (ReferenceEquals(staged, value))
                staged = null;
            if (ReferenceEquals(armed, value))
                armed = null;
        }
    } // Token remains spent.
    internal DailyRoute Resolve(Guid requestedRun, Guid requestedInstance, DailyRedirectContext context)
    {
        lock (sync)
        {
            if (ended || requestedRun != run || requestedInstance != instance)
                throw new InvalidDataException("Unknown run/instance/publication.");
            var p = published.GetValueOrDefault(context.Token) ?? (armed?.Token == context.Token ? armed : null);
            if (p is null || p.NativeRevision != context.Revision)
                throw new InvalidDataException("Unknown publication.");
            return p.Resolve(context.Ordinal);
        }
    }
    internal void EndRun()
    {
        lock (sync)
        {
            ended = true;
            published.Clear();
            staged = null;
            armed = null;
        }
    }
    internal static DailyRedirectContext ParseContext(byte[] bytes)
    {
        if (bytes.Length != 72 || BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6)) != 72 || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(68)) != 0)
            throw new InvalidDataException("Exact ABI 1.2 context required.");
        Guid token = DailyDriverWire.ReadToken(bytes.AsSpan(48, 16));
        if (token == Guid.Empty)
            throw new InvalidDataException("Empty publication.");
        byte[] prefix = bytes.AsSpan(0, 48).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(prefix.AsSpan(6), 48);
        ulong revision = BinaryPrimitives.ReadUInt64LittleEndian(prefix.AsSpan(8));
        var destination = WfpRedirectMetadata.ParseContext(prefix, revision);
        return new(token, revision, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(64)), destination);
    }
}
internal sealed class RoutingTcpRelay(
    RoutePublications publications,
    Guid run,
    Guid instance,
    IRedirectSocketIo io,
    Action<Socket>? track = null,
    RecentConnections? recent = null,
    DailyRelayCapture? capture = null)
{
    internal async Task RelayAsync(Socket accepted, CancellationToken lifetime)
    {
        using (accepted)
        {
            ValidateAccepted(accepted);
            byte[] bytes = new byte[72];
            if (io.Query(accepted, WfpRedirectMetadata.QueryContext, bytes) != 72)
                throw new InvalidDataException();
            var context = RoutePublications.ParseContext(bytes);
            var route = publications.Resolve(run, instance, context);
            byte[] records = new byte[WfpRedirectRecords.MaximumBytes];
            int count = io.Query(accepted, WfpRedirectMetadata.QueryRecords, records);
            if (count <= 0 || count > records.Length)
                throw new InvalidDataException();
            await RelayResolvedAsync(accepted, context, route, new WfpRedirectRecords(records.AsSpan(0, count)), lifetime);
        }
    }
    // Internal trusted-adapter handoff only; it neither discovers attribution nor fabricates WFP records.
    internal async Task RelayAttributedAsync(Socket accepted, DailyRedirectContext context, CancellationToken lifetime)
    {
        using (accepted)
        {
            ValidateAccepted(accepted);
            var snapshot = ResolveAttributed(context);
            await RelayResolvedAsync(accepted, snapshot.Context, snapshot.Route, null, lifetime);
        }
    }
    internal (DailyRedirectContext Context, DailyRoute Route) ResolveAttributed(DailyRedirectContext context)
    {
        if (context is null)
            throw new InvalidDataException("Missing attributed context.");
        var snapshot = context with
        {
            Destination = ExperimentalTcpRelay.SnapshotAttributedDestination(context.Destination, context.Revision)
        };
        return (snapshot, publications.Resolve(run, instance, snapshot));
    }
    private static void ValidateAccepted(Socket accepted)
    {
        if (accepted.AddressFamily != AddressFamily.InterNetwork ||
            accepted.SocketType != SocketType.Stream || accepted.ProtocolType != ProtocolType.Tcp ||
            !accepted.Connected ||
            accepted.LocalEndPoint is not System.Net.IPEndPoint local || !System.Net.IPAddress.IsLoopback(local.Address))
            throw new InvalidDataException("Expected a connected local IPv4 TCP socket.");
    }
    private Task RelayResolvedAsync(Socket accepted, DailyRedirectContext context, DailyRoute route, WfpRedirectRecords? records, CancellationToken lifetime)
    {
        var proxy = ProxyCredentialProtection.Endpoint(route.Upstream);
        var relay = new ExperimentalTcpRelay(new()
        {
            ExplicitlyEnabled = true,
            Revision = context.Revision,
            Upstream = proxy,
            DailyEndpoint = route.Upstream,
            ResolveDailyEndpoint = true
        }, io, track);
        Action<bool>? handshake = (recent is null && capture is null) ? null : success =>
        {
            recent?.Record(run, instance, route, success);
            capture?.Record(run, instance, context, success);
        };
        return records is null ? relay.RelayAttributedAsync(accepted, lifetime, context.Destination, handshake) : relay.RelayAcceptedAsync(accepted, lifetime, new(context.Destination, records), handshake);
    }
}
