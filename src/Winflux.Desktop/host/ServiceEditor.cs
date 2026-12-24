using System.IO;
using System.Globalization;
using AppRoute.Contracts;
using AppRoute.Desktop;

internal static class ServiceSnapshot
{
    internal record Proxy(string id, string name, string protocol, string address, string port,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? auth = null);
    internal record Rule(string id, string app, string route, bool enabled,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? follow = null);
    internal record Config(Proxy[] proxies, Rule[] rules);
    internal record Row(string app, string via, string time, int run, bool ok, bool previous, bool oldPath, Guid ruleId);
    internal record View(string revision, string state, string phase, string? driverCode, bool different, Config config, Row[] history, bool recordsAvailable, bool recordsNotStarted, bool historyUnavailable,
        Guid? runId, string? activeRevision, Guid? publication, int applied, Guid? operation, bool stopPending, Guid? epoch, string? through,
        AppPathPlan? paths = null, Guid? historyRuleId = null, string? autoIssue = null);

    internal static async Task<DailyConnectionsResult> ReadHistory(RoutingClient client, Guid? ruleId)
    {
        var records = await client.Send<DailyConnectionsResult>(DailyRoutingProtocol.GetConnections,
            new DailyGetConnectionsPayload(ruleId, null, DailyRoutingProtocol.MaxConnectionResults));
        if (ruleId.HasValue && records.Connections.Any(c => c.RuleId != ruleId))
            throw new InvalidDataException("Unexpected rule in history");
        return records;
    }

    internal static View Project(DailyRoutingState state, DailyConnectionsResult? records)
    {
        bool running = state.State == ExperimentalRunState.Running;
        var config = running ? state.ActiveConfiguration : state.SavedConfiguration;
        var proxies = config?.Upstreams.Select(p => new Proxy(p.Id.ToString(), p.Name,
            p.Kind switch
            {
                ExperimentalProxyKind.HttpConnect => "HTTP",
                ExperimentalProxyKind.HttpsConnect => "HTTPS",
                ExperimentalProxyKind.Socks5 => "SOCKS5",
                _ => throw new InvalidDataException()
            }, p.Ipv4, p.Port.ToString(CultureInfo.InvariantCulture), PendingLogins.Key(p.ProtectedLogin))).ToArray() ?? [];
        var rules = config?.Rules.Select(r => new Rule(r.Id.ToString(), r.Executable, r.Action switch
        {
            ExperimentalAction.Proxy => r.UpstreamId!.Value.ToString(),
            ExperimentalAction.Direct => "direct",
            ExperimentalAction.Block => "block",
            _ => throw new InvalidDataException()
        }, r.Enabled, r.FollowRuleId?.ToString())).ToArray() ?? [];
        bool available = records?.Availability == DailyConnectionAvailability.Available;
        // The run ID survives a service restart, the in-memory handshakes do not.
        // A failed read is null and must keep its error even on a stopped machine.
        bool inactive = records?.Availability == DailyConnectionAvailability.Unavailable &&
            state.State is ExperimentalRunState.Stopped or ExperimentalRunState.Idle;
        var rows = available ? records!.Connections.OrderByDescending(c => c.Sequence).Select(c =>
        {
            var name = c.UpstreamName ?? "历史代理";
            var current = running && state.RunId == c.RunId;
            var rule = current ? config?.Rules.FirstOrDefault(r => r.Id == c.RuleId) : null;
            bool oldPath = rule is not null && !string.Equals(rule.Executable, c.Executable, StringComparison.OrdinalIgnoreCase);
            bool previous = current && (oldPath || rule is not { Enabled: true } || rule.UpstreamId != c.UpstreamId ||
                c.ValidThroughRevision != state.NativeRevision || c.UpstreamName is null);
            return new Row(c.Executable, name, c.ObservedAt.ToLocalTime().ToString("HH:mm:ss"), current ? 1 : 0,
                c.Outcome == DailyConnectionOutcome.Succeeded, previous, oldPath, c.RuleId);
        }).ToArray() : Array.Empty<Row>();
        const string prefix = "daily_driver_open_failed_";
        var code = state.State != ExperimentalRunState.Stopped ? null :
            state.ReasonCode == "daily_driver_open_failed" ? "unknown" :
            state.ReasonCode is { } reason &&
                reason.StartsWith(prefix, StringComparison.Ordinal) && uint.TryParse(reason[prefix.Length..], out var n) ? n.ToString() : null;
        return new(state.SavedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture), state.State.ToString(), state.ApplyPhase.ToString(), code, running && state.ActiveSavedRevision != state.SavedRevision,
            new(proxies, rules), rows, available, inactive && state.RunId is null, inactive && state.RunId is not null, state.RunId, state.ActiveSavedRevision?.ToString(CultureInfo.InvariantCulture),
            state.ActivePublicationId, (int)Math.Clamp((state.NativeRevision ?? 1) - 1, 0, 20), state.ApplyOperationId,
            state.ReasonCode is "daily_stop_requested" or "daily_stop_unverified",
            available ? records!.Epoch : null, available ? records!.ThroughSequence.ToString(CultureInfo.InvariantCulture) : null);
    }
}

// The renderer only receives a non-reversible reference. The encrypted envelope
// lives in the installed service or, before a save/apply, this window's pending map.
internal sealed class PendingLogins
{
    readonly Dictionary<Guid, string> values = new();
    internal static string? Key(string? blob) => blob == null ? null : Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(blob)));
    internal string Stage(Guid id, string blob)
    {
        if (!DailyRoutingValidation.ValidEnvelope(blob))
            throw new InvalidDataException();
        if (!values.ContainsKey(id) && values.Count >= DailyRoutingProtocol.MaxUpstreams * 2)
            values.Remove(values.Keys.First());
        values[id] = blob;
        return Key(blob)!;
    }
    internal void Clear() => values.Clear();
    internal static string? Resolve(ServiceSnapshot.Proxy p, DailyRoutingState? state, PendingLogins? pending)
    {
        if (p.auth == null)
            return null;
        var id = Guid.ParseExact(p.id, "D");
        foreach (var prior in new[] { state?.SavedConfiguration, state?.ActiveConfiguration })
        {
            var original = prior?.Upstreams.SingleOrDefault(u => u.Id == id);
            if (original?.ProtectedLogin is { } old && Key(old) == p.auth)
                return old;
        }
        if (pending != null && pending.values.TryGetValue(id, out var staged) && Key(staged) == p.auth)
            return staged;
        throw new InvalidDataException("Unknown proxy login.");
    }
}

internal sealed class ServiceEditor(RoutingClient client, PendingLogins? pending = null)
{
    internal sealed record Login(Guid id, string protocol, string address, string port, string username, string password)
    {
        public override string ToString() => "Proxy login [redacted]";
    }
    static ExperimentalProxyKind Kind(string value) => value switch
    {
        "HTTP" => ExperimentalProxyKind.HttpConnect,
        "HTTPS" => ExperimentalProxyKind.HttpsConnect,
        "SOCKS5" => ExperimentalProxyKind.Socks5,
        _ => throw new InvalidDataException()
    };
    internal sealed record Command(string op, Guid requestId, string revision, ServiceSnapshot.Config? config = null,
        bool confirmed = false, Guid? proxyId = null, Guid? runId = null, string? activeRevision = null, Guid? publication = null, Guid? epoch = null, string? through = null,
        AppPathChange[]? pathUpdates = null, Guid? ruleId = null, Login? login = null);
    internal sealed record Result(
        string status,
        string? revision = null,
        ServiceSnapshot.View? view = null,
        Guid? operation = null,
        string? auth = null,
        string? pathNotice = null);

    internal static DailyConfiguration ConvertDraft(
        ServiceSnapshot.Config draft,
        ExperimentalAcknowledgments? prior,
        bool confirmed,
        DailyRoutingState? state = null,
        PendingLogins? pending = null)
    {
        var ack = prior ?? (confirmed ? new ExperimentalAcknowledgments
        {
            UnmatchedDirect = true,
            LoopbackExempt = true,
            MatchedNonTcpBlocked = true,
            ProxyIpv6Blocked = true,
            PrivateBypassNotImplemented = true
        } : throw new InvalidDataException());
        var model = new DailyConfiguration
        {
            SchemaVersion = DailyRoutingProtocol.SchemaVersion,
            Acknowledge = ack,
            Upstreams = draft.proxies.Select(p => new DailyUpstream
            {
                Id = Guid.ParseExact(p.id, "D"),
                Name = p.name,
                Ipv4 = p.address,
                Port = int.Parse(p.port, NumberStyles.None, CultureInfo.InvariantCulture),
                Kind = Kind(p.protocol),
                ProtectedLogin = PendingLogins.Resolve(p, state, pending)
            }).ToArray(),
            Rules = draft.rules.Select(r => new DailyRule
            {
                Id = Guid.ParseExact(r.id, "D"),
                Executable = r.app,
                Enabled = r.enabled,
                Action = r.route switch { "direct" => ExperimentalAction.Direct, "block" => ExperimentalAction.Block, _ => ExperimentalAction.Proxy },
                UpstreamId = r.route is "direct" or "block" ? null : Guid.ParseExact(r.route, "D")
            }).ToArray()
        };
        var previous = state?.State == ExperimentalRunState.Running ? state.ActiveConfiguration : state?.SavedConfiguration;
        if (previous != null)
        {
            // A renderer can detach a helper but cannot manufacture a relationship.
            // When a route is edited on the parent, publish its followers atomically.
            var priorRules = previous.Rules.ToDictionary(r => r.Id);
            var requested = model.Rules.ToDictionary(r => r.Id);
            var adjusted = new List<DailyRule>();
            for (int i = 0; i < draft.rules.Length; i++)
            {
                var rule = model.Rules[i];
                if (draft.rules[i].follow is { } link)
                {
                    if (!priorRules.TryGetValue(rule.Id, out var old) || old.FollowRuleId is not Guid parent ||
                       link != parent.ToString())
                        throw new InvalidDataException();
                    if (!requested.TryGetValue(parent, out var main))
                        continue;
                    rule = rule with
                    {
                        FollowRuleId = parent,
                        Enabled = main.Enabled,
                        Action = main.Action,
                        UpstreamId = main.UpstreamId
                    };
                }
                adjusted.Add(rule);
            }
            var exclusions = (previous.ExcludedHelpers ?? []).Where(x => requested.ContainsKey(x.ParentId)).ToList();
            foreach (var old in previous.Rules)
            {
                if (old.FollowRuleId is not Guid parent || !requested.ContainsKey(parent) || requested.ContainsKey(old.Id))
                    continue;
                var key = AppPathUpdates.Exclusion(priorRules[parent], old.Executable);
                if (!exclusions.Contains(key))
                    exclusions.Add(key);
            }
            model = model with
            {
                Rules = adjusted.ToArray(),
                ExcludedHelpers = exclusions.Count == 0 ? null : exclusions.ToArray()
            };
        }
        if (DailyRoutingValidation.Validate(model).Count != 0)
            throw new InvalidDataException();
        return model;
    }
    Task<DailyRoutingState> Read() => client.Send<DailyRoutingState>(DailyRoutingProtocol.GetState, new DailyGetStatePayload());
    internal static bool Same(DailyConfiguration? a, DailyConfiguration b) => a != null && a.Acknowledge == b.Acknowledge &&
        a.SchemaVersion == b.SchemaVersion && a.Upstreams.SequenceEqual(b.Upstreams) && a.Rules.SequenceEqual(b.Rules) &&
        (a.ExcludedHelpers ?? []).SequenceEqual(b.ExcludedHelpers ?? []);
    static bool Stopped(DailyRoutingState state) => state.State is ExperimentalRunState.Idle or ExperimentalRunState.Stopped;

    internal async Task<Result> Execute(Command command)
    {
        if (command.op == "daily.protect")
        {
            if (command.requestId == Guid.Empty || command.login is not { } login || pending == null)
                return new("invalid");
            try
            {
                var payload = new DailyProtectLoginPayload(login.id, Kind(login.protocol), login.address,
                    int.Parse(login.port, NumberStyles.None, CultureInfo.InvariantCulture), login.username, login.password);
                if (!DailyRoutingValidation.ValidLogin(payload))
                    return new("invalid");
                var result = await client.Send<DailyProtectedLogin>(DailyRoutingProtocol.ProtectLogin, payload);
                return new("protected", auth: pending.Stage(login.id, result.Blob));
            }
            catch (Exception)
            {
                return new("credentialUnavailable");
            }
        }
        if (command.requestId == Guid.Empty || command.op is not ("daily.save" or "daily.test") ||
            !long.TryParse(command.revision, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision == long.MaxValue)
            return new("invalid");
        try
        {
            var state = await Read();
            if (!Stopped(state))
                return new("running");
            if (command.op == "daily.test")
            {
                if (revision != state.SavedRevision)
                    return new("conflict");
                var upstream = state.SavedConfiguration?.Upstreams.SingleOrDefault(p => p.Id == command.proxyId);
                if (upstream == null)
                    return new("invalid");
                var test = await client.Send<DailyTestUpstreamResult>(DailyRoutingProtocol.TestUpstream, new DailyTestUpstreamPayload(upstream.Id, revision));
                if (!DailyRoutingValidation.IsCurrentTestResult(test, upstream, revision))
                    return new("unavailable");
                if ((await Read()).SavedRevision != revision)
                    return new("conflict");
                if (test.ReasonCode == "probe_auth_failed")
                    return new("authFailed");
                if (test.ReasonCode == "proxy_tls_failed")
                    return new("tlsFailed");
                return new(test.Outcome switch
                {
                    DailyTestOutcome.Succeeded => "passed",
                    DailyTestOutcome.Failed => "failed",
                    _ => "unavailable"
                });
            }
            if (command.config == null)
                return new("invalid");
            if (state.SavedConfiguration == null && !command.confirmed)
                return new("consent");
            DailyConfiguration next;
            try
            {
                next = ConvertDraft(command.config, state.SavedConfiguration?.Acknowledge, command.confirmed, state, pending);
            }
            catch (Exception)
            {
                return new("invalid");
            }
            // A lost reply can be retried with the same IDs. Never advance the base to force a save.
            if (state.SavedRevision == revision + 1 && Same(state.SavedConfiguration, next))
                return new("saved", state.SavedRevision.ToString(CultureInfo.InvariantCulture));
            if (state.SavedRevision != revision)
                return new("conflict");
            if (Same(state.SavedConfiguration, next))
                return new("saved", command.revision);
            try
            {
                var receipt = await client.Send<ExperimentalSaveResult>(DailyRoutingProtocol.Save, new DailySavePayload(revision, next));
                if (receipt.SavedRevision == revision + 1)
                    return new("saved", receipt.SavedRevision.ToString(CultureInfo.InvariantCulture));
            }
            catch (RoutingServiceException)
            {
                throw;
            }
            catch (Exception) { /* Check durable state before reporting success or offering a retry. */ }
            var check = await Read();
            if (check.SavedRevision == revision + 1 && Same(check.SavedConfiguration, next))
                return new("saved", check.SavedRevision.ToString(CultureInfo.InvariantCulture));
            return new(check.SavedRevision == revision ? "unavailable" : "conflict");
        }
        catch (RoutingServiceException ex)
        {
            return new(ex.Code switch
            {
                "credential_unavailable" => "credentialUnavailable",
                "revision_conflict" => "conflict",
                "run_conflict" => "running",
                "invalid_request" => "invalid",
                _ => "unavailable"
            });
        }
        catch (Exception)
        {
            return new("unavailable");
        }
    }
}
