using System.Text.Json;
using AppRoute.Contracts;

var options = WireJson.CreateOptions();
foreach (var type in new[] { typeof(ProxyKind), typeof(RuleAction), typeof(Transport), typeof(BackendState), typeof(LockState), typeof(MatchKind) })
{
    try { JsonSerializer.Deserialize("0", type, options); throw new Exception($"Numeric {type.Name} accepted"); }
    catch (JsonException) { }
    try { JsonSerializer.Deserialize("\"not-a-value\"", type, options); throw new Exception($"Unknown {type.Name} accepted"); }
    catch (JsonException) { }
}
var validRule = new Rule { Id = Guid.NewGuid(), Name = "r", MatchKind = MatchKind.Executable, MatchValue = "app.exe", Action = RuleAction.Direct };
var profile = new Profile { Id = Guid.NewGuid(), Name = "p", Rules = new[] { validRule } };
void ExpectError(Profile? p, string code) { if (!ContractValidation.Validate(p).Any(e => e.Code == code)) throw new Exception($"Missing {code}"); }
if (ContractValidation.Validate(profile).Count != 0) throw new Exception("Valid profile rejected");
ExpectError(null, "required");
ExpectError(profile with { Proxies = null!, Rules = null! }, "required");
ExpectError(profile with { Proxies = new Proxy[] { null! }, Rules = new Rule[] { null! } }, "null_item");
ExpectError(profile with { Rules = new[] { validRule with { Hosts = null!, IpOrCidrs = new string[] { null! }, Exclusions = null!, Ports = new PortRange[] { null! } } } }, "invalid_port_range");
ExpectError(profile with { Rules = new[] { validRule with { Ports = null! } } }, "required");
ExpectError(profile with { Rules = new[] { validRule with { NetworkLock = true } } }, "direct_policy_conflict");
ExpectError(profile with { Rules = new[] { validRule with { AllowDirectOnProxyFailure = true } } }, "direct_policy_conflict");
ExpectError(profile with { Rules = new[] { validRule with { Action = (RuleAction)999, MatchKind = (MatchKind)999 } } }, "invalid_rule");
ExpectError(profile with { Proxies = new[] { new Proxy { Id = Guid.NewGuid(), Name = "p", Host = "host", Port = 1, Kind = (ProxyKind)999 } } }, "invalid_proxy");
Console.WriteLine("Contract checks passed.");

static ExperimentalRequest Request(string operation, string payload) => new() { Version = new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor), RequestId = Guid.NewGuid(), Operation = operation, Payload = JsonDocument.Parse(payload).RootElement.Clone() };
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static void Rejected(string json) { try { ExperimentalProtocol.Parse<ExperimentalRequest>(System.Text.Encoding.UTF8.GetBytes(json)); throw new Exception("Invalid JSON accepted"); } catch (JsonException) { } }
var validConfig = new ExperimentalConfiguration { SchemaVersion = ExperimentalProtocol.SchemaVersion, Proxy = new() { Ipv4 = "127.0.0.1", Port = 1080 }, Rules = new[] { new ExperimentalRule { Executable = @"C:\Apps\a.exe", Action = ExperimentalAction.Proxy } }, Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true } };
Check(ExperimentalValidation.ValidateConfiguration(validConfig).Count == 0, "valid config");
Check(ExperimentalValidation.ValidateConfiguration(validConfig with { Proxy = new() { Ipv4 = "::1", Port = 1080 } }).Count != 0, "IPv6 accepted");
Check(ExperimentalValidation.ValidateConfiguration(validConfig with { Rules = new ExperimentalRule[] { null! } }).Count != 0, "null rule accepted");
Check(ExperimentalValidation.ValidateConfiguration(validConfig with { Rules = new[] { validConfig.Rules[0] with { Action = (ExperimentalAction)99 } } }).Count != 0, "invalid enum accepted");
Check(ExperimentalValidation.ValidateConfiguration(validConfig with { Acknowledge = validConfig.Acknowledge with { PrivateBypassNotImplemented = false } }).Count != 0, "ack missing");
Check(ExperimentalValidation.Validate(Request("start", "{\"expectedSavedRevision\":1,\"durationSeconds\":1}")).Count == 0, "start minimum");
Check(ExperimentalValidation.Validate(Request("start", "{\"expectedSavedRevision\":1,\"durationSeconds\":600}")).Count == 0, "start maximum");
Check(ExperimentalValidation.Validate(Request("start", "{\"expectedSavedRevision\":0,\"durationSeconds\":601}")).Count == 2, "start bounds");
Check(ExperimentalValidation.Validate(Request("stop", "{\"runId\":\"00000000-0000-0000-0000-000000000000\"}")).Count != 0, "empty run");
Check(ExperimentalValidation.Validate(Request("get_state", "{\"ownerSid\":\"S-1-5-18\"}")).Count != 0, "unknown payload");
var configJson = JsonSerializer.Serialize(validConfig, ExperimentalProtocol.CreateJsonOptions());
Check(ExperimentalValidation.Validate(Request("save", "{\"expectedSavedRevision\":0,\"configuration\":" + configJson + "}")).Count == 0, "save");
Check(ExperimentalValidation.Validate(Request("save", "{\"expectedSavedRevision\":0,\"configuration\":" + configJson.Replace("\"Proxy\"", "0") + "}")).Count != 0, "numeric enum");
Rejected("{\"version\":{\"major\":1,\"minor\":0},\"requestId\":\"11111111-1111-1111-1111-111111111111\",\"operation\":\"get_state\",\"payload\":{},\"payload\":{}}");
Rejected("{\"version\":{\"major\":1,\"minor\":0},\"requestId\":\"11111111-1111-1111-1111-111111111111\",\"operation\":\"get_state\",\"payload\":{},\"ownerSid\":\"x\"}");
Console.WriteLine("Experimental contract checks passed.");
static void ParseFails<T>(string json) { try { ExperimentalProtocol.Parse<T>(System.Text.Encoding.UTF8.GetBytes(json)); throw new Exception("Missing constructor field accepted"); } catch (JsonException) { } }
ParseFails<ExperimentalVersion>("{\"major\":1}");
ParseFails<ExperimentalVersion>("{\"minor\":0}");
ParseFails<ExperimentalError>("{\"code\":\"bad\",\"message\":\"bad\"}");
ParseFails<ExperimentalAccepted>("{}");
ParseFails<ExperimentalSaveResult>("{}");
Check(ExperimentalValidation.Validate(Request("save", "{\"expectedSavedRevision\":0,\"configuration\":" + configJson.Replace("\"Proxy\"", "\"proxy\"") + "}")).Count != 0, "lowercase enum accepted");
ParseFails<ExperimentalState>("{\"state\":\"running\",\"savedRevision\":0}");
var id = Guid.NewGuid();
var ok = new ExperimentalResponse { Version = new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor), RequestId = id, Success = true, Payload = JsonDocument.Parse("{}").RootElement.Clone() };
Check(ExperimentalValidation.ValidateResponse(ok, id).Count == 0, "valid response");
Check(ExperimentalValidation.ValidateResponse(ok with { Error = new("bad", "bad", false) }, id).Count != 0, "inconsistent success");
Check(ExperimentalValidation.ValidateResponse(ok with { Success = false, Payload = null }, id).Count != 0, "missing error");
Check(ExperimentalValidation.ValidateResponse(ok, Guid.NewGuid()).Count != 0, "wrong response ID");
var running = new ExperimentalState { State = ExperimentalRunState.Running, SavedRevision = 1, SavedConfiguration = validConfig, RunId = id, AppliedSavedRevision = 1, ObservedNativeRevision = 1 };
Check(ExperimentalValidation.ValidateState(running).Count == 0, "valid running");
Check(ExperimentalValidation.ValidateState(running with { ObservedNativeRevision = null }).Count != 0, "inferred native revision");
Check(ExperimentalValidation.ValidateState(running with { SavedRevision = 0 }).Count != 0, "inconsistent saved config");
Check(ExperimentalValidation.ValidateState(new ExperimentalState { State = ExperimentalRunState.Unknown, SavedRevision = 0 }).Count == 0, "unknown without run");
Check(ExperimentalValidation.ValidateState(running with { State = ExperimentalRunState.Stopped }).Count == 0, "stopped history");
Check(ExperimentalValidation.ValidateState(running with { State = ExperimentalRunState.Starting, ObservedNativeRevision = null }).Count == 0, "starting without native revision");
Check(ExperimentalValidation.ValidateState(running with { State = ExperimentalRunState.Stopping, RunId = null }).Count != 0, "stopping without run");
Console.WriteLine("Experimental response boundary checks passed.");

foreach (var kind in new[] { ExperimentalProxyKind.Socks5, ExperimentalProxyKind.HttpConnect })
{
    var json = JsonSerializer.Serialize(validConfig with { Proxy = validConfig.Proxy with { Kind = kind } }, ExperimentalProtocol.CreateJsonOptions());
    var parsed = ExperimentalProtocol.Parse<ExperimentalConfiguration>(System.Text.Encoding.UTF8.GetBytes(json));
    Check(parsed.Proxy.Kind == kind && ExperimentalValidation.ValidateConfiguration(parsed).Count == 0, $"kind {kind} round trip");
}
var proxyJson = JsonSerializer.Serialize(validConfig.Proxy, ExperimentalProtocol.CreateJsonOptions());
foreach (var bad in new[] { proxyJson.Replace("\"kind\":\"Socks5\",", ""), proxyJson.Replace("\"Socks5\"", "null"), proxyJson.Replace("\"Socks5\"", "\"Unknown\""), proxyJson.Replace("\"Socks5\"", "\"socks5\""), proxyJson.Replace("\"Socks5\"", "0") }) ParseFails<ExperimentalProxy>(bad);
Check(ExperimentalValidation.ValidateConfiguration(validConfig with { SchemaVersion = 1 }).Count != 0, "old schema accepted");
Check(ExperimentalValidation.ValidateConfiguration(validConfig with { Proxy = validConfig.Proxy with { Kind = (ExperimentalProxyKind)99 } }).Count != 0, "undefined kind accepted");
Check(ExperimentalValidation.Validate(Request("get_state", "{}") with { Version = new(1, 0) }).Any(e => e.Code == ExperimentalProtocol.UnsupportedVersion), "old request version accepted");
Check(ExperimentalValidation.ValidateResponse(ok with { Version = new(1, 0) }, id).Count != 0, "old response version accepted");
Console.WriteLine("Experimental v2 checks passed.");
ParseFails<ExperimentalVersion>("{\"major\":\"2\",\"minor\":0}");
ParseFails<ExperimentalVersion>("{\"major\":2,\"minor\":\"0\"}");
ParseFails<ExperimentalConfiguration>(configJson.Replace("\"schemaVersion\":2", "\"schemaVersion\":\"2\""));
ParseFails<ExperimentalConfiguration>(configJson.Replace("\"port\":1080", "\"port\":\"1080\""));
Check(ExperimentalValidation.Validate(Request("save", "{\"expectedSavedRevision\":\"0\",\"configuration\":" + configJson + "}")).Count != 0, "quoted saved revision accepted");
Check(ExperimentalValidation.Validate(Request("start", "{\"expectedSavedRevision\":1,\"durationSeconds\":\"120\"}")).Count != 0, "quoted duration accepted");
Check(ExperimentalValidation.Validate(Request("start", "{\"expectedSavedRevision\":\"1\",\"durationSeconds\":120}")).Count != 0, "quoted start revision accepted");
Check(ExperimentalProtocol.Parse<ExperimentalVersion>(System.Text.Encoding.UTF8.GetBytes("{\"major\":2,\"minor\":0}")) == new ExperimentalVersion(2, 0), "numeric version rejected");
Check(ExperimentalValidation.Validate(Request("start", "{\"expectedSavedRevision\":1,\"durationSeconds\":120}")).Count == 0, "numeric start rejected");
Console.WriteLine("Experimental strict number checks passed.");
var stopId = Guid.NewGuid();
Check(ExperimentalValidation.Validate(Request("stop", "{\"runId\":null}")).Count == 0, "explicit null stop ID rejected");
Check(ExperimentalValidation.Validate(Request("stop", "{}")).Count != 0, "missing stop ID accepted");
Check(ExperimentalValidation.Validate(Request("stop", "{\"runId\":\"" + stopId + "\"}")).Count == 0, "nonempty stop ID rejected");
var nullStop = ExperimentalProtocol.Parse<ExperimentalStopPayload>(System.Text.Encoding.UTF8.GetBytes("{\"runId\":null}"));
Check(nullStop.RunId is null && JsonSerializer.Serialize(nullStop, ExperimentalProtocol.CreateJsonOptions()).Contains("\"runId\":null"), "null stop roundtrip");
Console.WriteLine("Experimental nullable stop checks passed.");
Check(ExperimentalValidation.Validate(Request("start", "{\"expectedSavedRevision\":1,\"durationSeconds\":null}")).Count == 0, "continuous duration rejected");
Check(ExperimentalValidation.Validate(Request("start", "{\"expectedSavedRevision\":1}")).Count != 0, "missing duration accepted");
foreach (var invalidDuration in new[] { "0", "-1", "601", "\"120\"", "true", "1.5" })
    Check(ExperimentalValidation.Validate(Request("start", "{\"expectedSavedRevision\":1,\"durationSeconds\":" + invalidDuration + "}")).Count != 0, "invalid duration accepted: " + invalidDuration);
Check(ExperimentalProtocol.IsValidDurationSeconds(null) && ExperimentalProtocol.IsValidDurationSeconds(1) && ExperimentalProtocol.IsValidDurationSeconds(600) && !ExperimentalProtocol.IsValidDurationSeconds(0) && !ExperimentalProtocol.IsValidDurationSeconds(601) && ExperimentalProtocol.DefaultDurationSeconds == 120, "duration helper");
var continuous = ExperimentalProtocol.Parse<ExperimentalStartPayload>(System.Text.Encoding.UTF8.GetBytes("{\"expectedSavedRevision\":1,\"durationSeconds\":null}"));
Check(continuous.DurationSeconds is null && JsonSerializer.Serialize(continuous, ExperimentalProtocol.CreateJsonOptions()).Contains("\"durationSeconds\":null"), "continuous duration roundtrip");
Console.WriteLine("Experimental continuous duration checks passed.");
var upstreamA = new DailyUpstream { Id = Guid.NewGuid(), Name = "A", Kind = ExperimentalProxyKind.Socks5, Ipv4 = "127.0.0.1", Port = 1080 };
var upstreamB = upstreamA with { Id = Guid.NewGuid(), Name = "B", Kind = ExperimentalProxyKind.HttpConnect, Port = 8080 };
var daily = new DailyConfiguration { SchemaVersion = DailyRoutingProtocol.SchemaVersion, Upstreams = new[] { upstreamA, upstreamB }, Rules = new[] { new DailyRule { Id = Guid.NewGuid(), Executable = @"C:\Apps\a.exe", Enabled = true, Action = ExperimentalAction.Proxy, UpstreamId = upstreamA.Id } }, Acknowledge = validConfig.Acknowledge };
Check(DailyRoutingValidation.Validate(daily).Count == 0, "daily config");
Check(DailyRoutingValidation.Validate(daily with { Upstreams = new[] { upstreamA, upstreamA } }).Count != 0, "duplicate upstream");
Check(DailyRoutingValidation.Validate(daily with { Rules = new[] { daily.Rules[0] with { UpstreamId = Guid.NewGuid() } } }).Count != 0, "dangling reference");
Check(DailyRoutingValidation.Validate(daily with { Rules = new[] { daily.Rules[0] with { Action = ExperimentalAction.Direct } } }).Count != 0, "direct reference");
Check(DailyRoutingValidation.Validate(new DailyApplyPayload { RunId = Guid.NewGuid(), ExpectedSavedRevision = 2, ExpectedActiveSavedRevision = 1, ExpectedPublicationId = Guid.NewGuid(), Configuration = daily }).Count == 0, "apply valid");
Check(DailyRoutingValidation.Validate(new DailyApplyPayload { RunId = Guid.Empty, ExpectedSavedRevision = 1, ExpectedActiveSavedRevision = 2, ExpectedPublicationId = Guid.Empty, Configuration = daily }).Count != 0, "apply identities");
var dailyJson = JsonSerializer.Serialize(daily, ExperimentalProtocol.CreateJsonOptions());
Check(ExperimentalProtocol.Parse<DailyConfiguration>(System.Text.Encoding.UTF8.GetBytes(dailyJson)).Upstreams.Count == 2, "daily strict roundtrip");
ParseFails<DailyConfiguration>(dailyJson.Replace("\"schemaVersion\":3", "\"schemaVersion\":\"3\""));
Console.WriteLine("Daily routing contract checks passed.");
var v3 = new ExperimentalVersion(DailyRoutingProtocol.Major, DailyRoutingProtocol.Minor);
ExperimentalRequest V3(string op, string body) => Request(op, body) with { Version = v3 };
Check(DailyRoutingValidation.ValidateRequest(V3("get_state", "{}")).Count == 0, "v3 get_state");
Check(DailyRoutingValidation.ValidateRequest(V3("get_state", "{\"x\":1}")).Count != 0, "v3 extra field");
Check(DailyRoutingValidation.ValidateRequest(V3("save", "{\"expectedSavedRevision\":0,\"configuration\":" + dailyJson + "}")).Count == 0, "v3 save");
Check(DailyRoutingValidation.ValidateRequest(V3("save", "{\"configuration\":" + dailyJson + "}")).Count != 0, "v3 missing revision");
Check(DailyRoutingValidation.ValidateRequest(V3("start", "{\"expectedSavedRevision\":1,\"durationSeconds\":null}")).Count == 0, "v3 continuous");
Check(DailyRoutingValidation.ValidateRequest(V3("start", "{\"expectedSavedRevision\":1}")).Count != 0, "v3 missing duration");
Check(DailyRoutingValidation.ValidateRequest(V3("stop", "{\"runId\":null}")).Count == 0, "v3 null stop");
Check(DailyRoutingValidation.ValidateRequest(V3("stop", "{}")).Count != 0, "v3 missing stop");
Check(DailyRoutingValidation.ValidateRequest(Request("get_state", "{}")).Any(e => e.Code == "unsupported_version"), "v2 not rejected");
Check(DailyRoutingValidation.ValidateResponse(ok with { Version = v3 }, id).Count == 0, "v3 response");
Check(DailyRoutingValidation.ValidateResponse(ok, id).Count != 0, "v2 response accepted");
Check(!DailyRoutingValidation.IsValidAccepted(new(Guid.Empty)) && !DailyRoutingValidation.IsValidSaveResult(new(0)) && !DailyRoutingValidation.IsValidApplyAccepted(new(Guid.Empty, id, 1)), "invalid results");
var dailyState = new DailyRoutingState { State = ExperimentalRunState.Running, SavedRevision = 2, SavedConfiguration = daily, RunId = id, ActiveSavedRevision = 1, NativeRevision = 7, ActivePublicationId = Guid.NewGuid(), ActiveConfiguration = daily, ApplyPhase = DailyApplyPhase.None };
Check(DailyRoutingValidation.ValidateState(dailyState).Count == 0, "valid daily running");
Check(DailyRoutingValidation.ValidateState(dailyState with { State = ExperimentalRunState.Unknown }).Count != 0, "unknown claims active");
Check(DailyRoutingValidation.ValidateState(dailyState with { NativeRevision = null }).Count != 0, "partial active");
var pending = dailyState with { State = ExperimentalRunState.Unknown, ActiveSavedRevision = null, NativeRevision = null, ActivePublicationId = null, ActiveConfiguration = null, ApplyPhase = DailyApplyPhase.Applying, ApplyOperationId = Guid.NewGuid() };
Check(DailyRoutingValidation.ValidateState(pending).Count == 0, "pending unknown");
Check(DailyRoutingValidation.ValidateState(pending with { ApplyOperationId = null }).Count != 0, "phase without operation");
var stateJson = JsonSerializer.Serialize(pending, DailyRoutingProtocol.CreateJsonOptions());
Check(DailyRoutingProtocol.Parse<DailyRoutingState>(System.Text.Encoding.UTF8.GetBytes(stateJson)).ApplyPhase == DailyApplyPhase.Applying, "v3 strict phase");
try { DailyRoutingProtocol.Parse<DailyRoutingState>(System.Text.Encoding.UTF8.GetBytes(stateJson.Replace("\"Applying\"", "\"applying\""))); throw new Exception("wrong case accepted"); } catch (JsonException) { }
Console.WriteLine("Daily v3 runtime boundary checks passed.");
var testRequest = V3(DailyRoutingProtocol.TestUpstream, "{\"upstreamId\":\"" + upstreamA.Id + "\",\"expectedSavedRevision\":1}");
Check(DailyRoutingValidation.ValidateRequest(testRequest).Count == 0, "test request");
Check(DailyRoutingValidation.ValidateRequest(V3(DailyRoutingProtocol.TestUpstream, "{\"upstreamId\":\"" + upstreamA.Id + "\",\"expectedSavedRevision\":1,\"target\":\"example.com\"}")).Count != 0, "arbitrary target accepted");
Check(DailyRoutingValidation.ValidateRequest(V3(DailyRoutingProtocol.GetConnections, "{\"ruleId\":null,\"upstreamId\":null,\"limit\":101}")).Count != 0, "unbounded query");
Check(DailyRoutingValidation.ValidateRequest(V3(DailyRoutingProtocol.GetConnections, "{\"ruleId\":null,\"upstreamId\":null,\"limit\":100}")).Count == 0, "valid query");
Check(DailyRoutingValidation.ValidateRequest(V3(DailyRoutingProtocol.ClearConnections, "{\"epoch\":\"00000000-0000-0000-0000-000000000000\",\"throughSequence\":0}")).Count != 0, "empty epoch");
var testResult = new DailyTestUpstreamResult { UpstreamId = upstreamA.Id, SavedRevision = 1, Kind = upstreamA.Kind, Ipv4 = upstreamA.Ipv4, Port = upstreamA.Port, TestedAt = DateTimeOffset.UtcNow, Outcome = DailyTestOutcome.Succeeded };
Check(DailyRoutingValidation.IsCurrentTestResult(testResult, upstreamA, 1), "current test rejected");
Check(!DailyRoutingValidation.IsCurrentTestResult(testResult, upstreamA with { Port = 1081 }, 1) && !DailyRoutingValidation.IsCurrentTestResult(testResult, upstreamA, 2), "stale test accepted");
var conn = new DailyConnection { Sequence = 1, ObservedAt = DateTimeOffset.UtcNow, RunId = Guid.NewGuid(), RuleId = daily.Rules[0].Id, Executable = daily.Rules[0].Executable, UpstreamId = upstreamA.Id, Action = ExperimentalAction.Proxy, Outcome = DailyConnectionOutcome.Failed };
var connections = new DailyConnectionsResult { Availability = DailyConnectionAvailability.Available, Epoch = Guid.NewGuid(), ThroughSequence = 1, Connections = new[] { conn } };
Check(DailyRoutingValidation.IsValidConnectionsResult(connections), "connections rejected");
Check(!DailyRoutingValidation.IsValidConnectionsResult(connections with { Connections = new[] { conn, conn } }) && !DailyRoutingValidation.IsValidConnectionsResult(connections with { Connections = new[] { conn with { Action = ExperimentalAction.Direct } } }) && !DailyRoutingValidation.IsValidConnectionsResult(connections with { Availability = DailyConnectionAvailability.Unavailable }), "bad connection results accepted");
Console.WriteLine("Daily observations contract checks passed.");
var wireClear = V3(DailyRoutingProtocol.ClearConnections, "{\"epoch\":\"" + connections.Epoch + "\",\"throughSequence\":1}");
Check(DailyRoutingValidation.ValidateRequest(wireClear).Count == 0 && DailyRoutingValidation.ValidateRequest(V3(DailyRoutingProtocol.ClearConnections, "{\"epoch\":\"" + connections.Epoch + "\",\"throughSequence\":-1}")).Count != 0, "clear bounds");
var wireResults = JsonSerializer.Serialize(connections, DailyRoutingProtocol.CreateJsonOptions());
Check(DailyRoutingValidation.IsValidConnectionsResult(DailyRoutingProtocol.Parse<DailyConnectionsResult>(System.Text.Encoding.UTF8.GetBytes(wireResults))), "observation roundtrip");
try { DailyRoutingProtocol.Parse<DailyConnectionsResult>(System.Text.Encoding.UTF8.GetBytes(wireResults.Replace("\"Failed\"", "\"failed\""))); throw new Exception("wrong outcome case accepted"); } catch (JsonException) { }
