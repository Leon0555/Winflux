using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

int count = 0, failed = 0;
void Check(string name, bool ok) { count++; if (!ok) { failed++; Console.WriteLine($"FAIL {name}"); } }
var path = Path.Combine(Path.GetTempPath(), "approute-qa-" + Guid.NewGuid().ToString("N") + ".db");
try
{
    const string sid = "S-1-5-21-qa";
    var service = new ControlService(new ConfigurationStore(path), sid);
    var options = WireJson.CreateOptions();
    var profile = new Profile { Id = Guid.NewGuid(), Name = "QA" };
    ServiceRequest Request(string operation, object? payload = null, long? revision = null, Guid? id = null) => new() { Version = new(1, 0), RequestId = id ?? Guid.NewGuid(), Operation = operation, ExpectedRevision = revision, Payload = JsonSerializer.SerializeToElement(payload, options) };
    ServiceResponse Send(ServiceRequest req, string caller = sid) => service.Handle(JsonSerializer.SerializeToUtf8Bytes(req, options), caller);
    bool Error(ServiceResponse response, string code) => !response.Success && response.Error?.Code == code && response.ActiveRevision == 0;
    WorkspaceState State() => JsonSerializer.Deserialize<WorkspaceState>(Send(Request(ServiceOperations.GetState)).Payload!.Value, options)!;
    Check("initial state", State() is { SavedRevision: 0, SavedProfile: null, Engine.Backend: BackendState.Unavailable, Engine.NetworkLock: LockState.Unavailable, Engine.ActiveRevision: 0 });
    Check("malformed json", Error(service.Handle(Encoding.UTF8.GetBytes("{"), sid), "invalid_request"));
    Check("invalid utf8", Error(service.Handle([0xff], sid), "invalid_request"));
    Check("unknown operation", Error(Send(Request("other")), "invalid_request"));
    Check("unsupported version", Error(Send(Request(ServiceOperations.GetState) with { Version = new(1, 1) }), "unsupported_version"));
    Check("unauthorized", Error(Send(Request(ServiceOperations.GetState), "other"), "unauthorized"));
    Check("unexpected arguments", Error(Send(Request(ServiceOperations.GetState, new { x = 1 })), "invalid_request"));
    Check("empty request ID", Error(Send(Request(ServiceOperations.GetState) with { RequestId = Guid.Empty }), "invalid_request"));
    Check("start unavailable", Error(Send(Request(ServiceOperations.StartEngine)), "unavailable"));
    var invalid = profile with { Name = " " };
    Check("invalid profile rejected", Error(Send(Request(ServiceOperations.SaveProfile, new SaveProfilePayload(invalid), 0)), "invalid_request"));
    Check("invalid profile did not persist", State() is { SavedRevision: 0, SavedProfile: null });
    var save = Request(ServiceOperations.SaveProfile, new SaveProfilePayload(profile), 0);
    var saved = Send(save);
    Check("save draft", saved.Success && saved.ActiveRevision == 0 && saved.Payload!.Value.GetProperty("savedRevision").GetInt64() == 1);
    Check("saved and active separated", State() is { SavedRevision: 1, Engine.ActiveRevision: 0, Engine.Backend: BackendState.Unavailable });
    service = new ControlService(new ConfigurationStore(path), sid);
    var replay = Send(save);
    Check("replay after reopen", replay.Success && replay.Payload!.Value.GetProperty("savedRevision").GetInt64() == 1 && State().SavedRevision == 1);
    Check("same id different payload", Error(Send(save with { Payload = JsonSerializer.SerializeToElement(new SaveProfilePayload(profile with { Name = "changed" }), options) }), "invalid_request"));
    Check("stale revision conflict", Error(Send(Request(ServiceOperations.SaveProfile, new SaveProfilePayload(profile), 0)), "revision_conflict"));
    var gate = new ManualResetEventSlim(false);
    var tasks = Enumerable.Range(0, 2).Select(i => Task.Run(() => { gate.Wait(); return Send(Request(ServiceOperations.SaveProfile, new SaveProfilePayload(profile with { Name = "race" + i }), 1)); })).ToArray();
    gate.Set(); Task.WaitAll(tasks);
    Check("concurrent one success", tasks.Count(t => t.Result.Success) == 1 && tasks.Count(t => Error(t.Result, "revision_conflict")) == 1);
    Check("race advances once", State().SavedRevision == 2 && State().Engine.ActiveRevision == 0);
    Check("start still unavailable", Error(Send(Request(ServiceOperations.StartEngine)), "unavailable") && State().Engine.Backend == BackendState.Unavailable);
}
finally { foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" }) if (File.Exists(path + suffix)) File.Delete(path + suffix); }
Console.WriteLine($"Acceptance: {count - failed}/{count} passed; {failed} failed");
return failed == 0 ? 0 : 1;
