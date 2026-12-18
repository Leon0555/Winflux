using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class ExperimentalOwnerBindingChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception("FAILED: " + name); passed++; Console.WriteLine("PASS " + name); }
        void Reject(Action action, string name)
        {
            bool rejected = false;
            try { action(); } catch (Exception e) when (e is InvalidDataException or JsonException) { rejected = true; }
            Check(rejected, name);
        }
        const string owner = "S-1-5-21-710-720-730-1007";
        const string other = "S-1-5-21-710-720-730-1008";
        const string oldOwner = "S-1-5-21-710-720-730-1001";
        var install = new BrokerInstallConfiguration("Winflux.Experimental.Install.v1", owner, new('A', 64), new('B', 64), "driver/AppRoute.sys");
        var parsed = ExperimentalProtocol.Parse<BrokerInstallConfiguration>(JsonSerializer.SerializeToUtf8Bytes(install, ExperimentalBrokerStore.Json));
        BrokerInstallation.ValidateConfiguration(parsed);
        Check(parsed.OwnerSid == owner, "protected configuration accepts a different device's canonical individual SID");
        foreach (var invalid in new[] { install with { OwnerSid = "S-1-5-18" }, install with { OwnerSid = "S-1-5-32-544" }, install with { Schema = "other" }, install with { ManifestSha256 = "bad" }, install with { DriverImageRelativePath = "other.sys" } })
            Reject(() => BrokerInstallation.ValidateConfiguration(invalid), "configuration retains owner/schema/hash/fixed-driver restrictions");
        string installJson = JsonSerializer.Serialize(install, ExperimentalBrokerStore.Json);
        Reject(() => ExperimentalProtocol.Parse<BrokerInstallConfiguration>(Encoding.UTF8.GetBytes(installJson[..^1] + ",\"installRoot\":\"C:\\\\Other\"}")), "installation root cannot be supplied in configuration");
        Check(BrokerInstallation.ExpectedRoot == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinfluxExperimental"), "fixed Program Files installation root retained");
        var config = new ExperimentalConfiguration
        {
            SchemaVersion = ExperimentalProtocol.SchemaVersion,
            Proxy = new() { Kind = ExperimentalProxyKind.HttpConnect, Ipv4 = "127.0.0.1", Port = 1080 },
            Rules = [new() { Executable = @"C:\Apps\a.exe", Action = ExperimentalAction.Proxy }, new() { Executable = @"C:\Apps\b.exe", Action = ExperimentalAction.Direct }, new() { Executable = @"C:\Apps\c.exe", Action = ExperimentalAction.Block }],
            Acknowledge = new() { UnmatchedDirect = true, LoopbackExempt = true, MatchedNonTcpBlocked = true, ProxyIpv6Blocked = true, PrivateBypassNotImplemented = true }
        };
        byte[] Request(string operation, object payload, Guid? id = null) => JsonSerializer.SerializeToUtf8Bytes(new ExperimentalRequest
        { Version = new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor), RequestId = id ?? Guid.NewGuid(), Operation = operation, Payload = JsonSerializer.SerializeToElement(payload, ExperimentalBrokerStore.Json) }, ExperimentalBrokerStore.Json);
        ExperimentalState State(ExperimentalBroker broker) => broker.Handle(Request("get_state", new { }), owner).Payload!.Value.Deserialize<ExperimentalState>(ExperimentalBrokerStore.Json)!;
        string scratch = Path.GetFullPath(Path.Combine("tests", "AppRoute.Service.Tests", ".scratch"));
        string root = Path.Combine(scratch, "owner-binding-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        string database = Path.Combine(root, "experiment.db");
        try
        {
            var runtime = new NoNativeRuntime();
            var broker = new ExperimentalBroker(parsed.OwnerSid, new(database), runtime); await broker.InitializeAsync();
            byte[] save = Request("save", new ExperimentalSavePayload { ExpectedSavedRevision = 0, Configuration = config });
            Check(broker.Handle(save, owner).Success && State(broker).SavedRevision == 1, "configured owner saves independent persistent rules");
            Check(broker.Handle(save, owner).Success && State(broker).SavedRevision == 1, "configured owner replay remains deduplicated");
            byte[] before = File.ReadAllBytes(database);
            foreach (string caller in new[] { other, oldOwner, "S-1-5-18", "" })
            {
                foreach (byte[] request in new[] { Request("get_state", new { }), save, Request("save", new ExperimentalSavePayload { ExpectedSavedRevision = 1, Configuration = config }), Request("start", new ExperimentalStartPayload { ExpectedSavedRevision = 1, DurationSeconds = 1 }), Request("stop", new ExperimentalStopPayload { RunId = Guid.NewGuid() }) })
                {
                    var denied = broker.Handle(request, caller);
                    Check(!denied.Success && denied.Error?.Code == ExperimentalProtocol.Unauthorized && denied.Payload is null, "foreign caller denied read/mutation/replay without payload");
                }
            }
            Check(before.SequenceEqual(File.ReadAllBytes(database)) && runtime.NativeCalls == 0, "foreign requests leave database bytes unchanged and never dispatch runtime work");
            var restarted = new ExperimentalBroker(owner, new(database), new NoNativeRuntime());
            Check(State(restarted).SavedRevision == 1 && JsonSerializer.Serialize(State(restarted).SavedConfiguration, ExperimentalBrokerStore.Json) == JsonSerializer.Serialize(config, ExperimentalBrokerStore.Json), "same configured owner recovers ordered HTTP rules after reopening");
            foreach (string wrong in new[] { oldOwner, other })
            {
                var refused = new ExperimentalBroker(wrong, new(database), new NoNativeRuntime()); await refused.InitializeAsync();
                var state = refused.Handle(Request("get_state", new { }), wrong).Payload!.Value.Deserialize<ExperimentalState>(ExperimentalBrokerStore.Json)!;
                Check(state.State == ExperimentalRunState.Unavailable && state.ReasonCode == "experimental_store_incompatible" && refused.Handle(save, wrong).Error?.Code == ExperimentalProtocol.Unavailable, "persistent owner cannot be rebound by another configured SID");
            }
            Check(before.SequenceEqual(File.ReadAllBytes(database)) && Directory.GetFiles(root).Length == 1, "wrong-owner reopening does not modify bytes or create sidecars");
            Check(new ExperimentalBrokerPipe(broker, parsed.OwnerSid).PipeName == ExperimentalProtocol.PipePrefix + owner, "pipe identity derives from configured owner");
            var pipeAcl = new RawSecurityDescriptor(LocalPipeHost.RestrictedPipeSddl(parsed.OwnerSid));
            var pipeAces = pipeAcl.DiscretionaryAcl!.Cast<CommonAce>().ToArray();
            Check(pipeAcl.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) && pipeAces.Length == 2 && pipeAces.All(a => a.AceQualifier == AceQualifier.AccessAllowed) && pipeAces.Select(a => a.SecurityIdentifier.Value).Order().SequenceEqual(new[] { owner, "S-1-5-18" }.Order()), "actual pipe SDDL grants only configured owner and SYSTEM");
            var original = new RawSecurityDescriptor("O:SYG:SYD:(A;;GA;;;SY)(A;;GA;;;BA)"); byte[] bytes = new byte[original.BinaryLength]; original.GetBinaryForm(bytes, 0);
            foreach (int mask in new[] { BrokerOwnerInspection.ProcessMask, BrokerOwnerInspection.TokenMask })
            {
                var acl = new RawSecurityDescriptor(BrokerOwnerInspection.AddReadGrant(bytes, owner, mask), 0).DiscretionaryAcl!.Cast<CommonAce>().ToArray();
                Check(acl.Length == 3 && acl.Count(a => a.SecurityIdentifier.Value == owner && a.AccessMask == mask) == 1 && acl.All(a => a.SecurityIdentifier.Value != oldOwner && a.SecurityIdentifier.Value != other), "inspection descriptor grants exact minimal rights to configured owner");
            }
            var plan = ManagedExperimentalWorker.ToPlan(config, owner, _ => DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe" + '\0')));
            Check(new SecurityIdentifier(plan.OwnerSid, 0).Value == owner && plan.Rules.Select(r => r.Action).SequenceEqual(new[] { DriverRuleAction.Proxy, DriverRuleAction.Direct, DriverRuleAction.Block }), "worker policy contains configured binary SID and ordered actions");
            Check(ExperimentalProtocol.Major == 2 && ExperimentalProtocol.SchemaVersion == 2, "existing protocol and configuration schema retained");
            await broker.ShutdownAsync();
            Check(runtime.NativeCalls == 0, "owner-binding checks invoke no driver/worker operations");
        }
        finally
        {
            if (!Path.GetFullPath(root).StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Scratch cleanup escaped test directory.");
            foreach (string file in Directory.GetFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
        Console.WriteLine($"ALL {passed} OWNER BINDING CHECKS PASSED; synthetic SID, SQLite and in-memory descriptors only; no native/device/ACL writes.");
        return passed;
    }
    private sealed class NoNativeRuntime : IBrokerRuntime
    {
        internal int NativeCalls;
        public Task<bool> HasUnknownExistingObjectsAsync() => Task.FromResult(false);
        public Task LoadFreshDriverAsync() { NativeCalls++; throw new Exception("Unexpected native dispatch"); }
        public Task<IBrokerWorker> LaunchAsync(BrokerWorkerStart start, Action<BrokerWorkerObservation> observe, CancellationToken beforeLaunch) { NativeCalls++; throw new Exception("Unexpected worker dispatch"); }
        public Task UnloadOwnedDriverAsync() { NativeCalls++; throw new Exception("Unexpected native dispatch"); }
    }
}
