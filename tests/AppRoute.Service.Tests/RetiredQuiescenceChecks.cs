using System.ComponentModel;
using System.Text;
using System.Text.Json;
using AppRoute.Service;

internal static class RetiredQuiescenceChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label) { if (!condition) throw new Exception("FAILED: " + label); passed++; Console.WriteLine("PASS " + label); }
        void Refuse(Action action, string label)
        {
            bool refused = false;
            try { action(); } catch (Exception e) when (e is InvalidDataException or JsonException or UnauthorizedAccessException or Win32Exception) { refused = true; }
            Check(refused, label);
        }
        var names = new List<string>();
        var absent = BrokerWindowsServices.ObserveFixedServiceAbsence(name => { names.Add(name); return 1060; });
        Check(absent == (1060, 1060) && names.SequenceEqual(new[] { "AppRoute.Experimental.Broker", "AppRoute" }), "absence observer opens exactly the two fixed names and requires exact 1060 results");
        foreach (int code in new[] { 0, 1, 2, 3, 5, 6, 87, 1072 })
        {
            Refuse(() => BrokerWindowsServices.ObserveFixedServiceAbsence(name => name == BrokerInstallation.ServiceName ? code : 1060), "broker present/ambiguous/marked-for-delete is not absence");
            Refuse(() => BrokerWindowsServices.ObserveFixedServiceAbsence(name => name == "AppRoute" ? code : 1060), "driver present/ambiguous/marked-for-delete is not absence");
        }
        Refuse(() => BrokerWindowsServices.ObserveFixedServiceAbsence(_ => throw new Win32Exception(1060)), "an exception opening SCM is never converted into service absence");

        Guid request = Guid.NewGuid(); string[] args = [ExperimentalQuiescence.RetiredMode, request.ToString("D")];
        var good = new Probe(); var output = new StringWriter(); var errors = new StringWriter();
        Check(await ExperimentalQuiescence.RunRetiredAsync(args, good, output, errors) == 0 && good.Calls == 3 && errors.ToString() == "", "complete retired fake observation emits success without native operations");
        string json = output.ToString().Trim(); byte[] bytes = Encoding.UTF8.GetBytes(json);
        var receipt = ExperimentalQuiescence.ParseRetiredReceipt(bytes);
        Check(receipt.Schema == ExperimentalQuiescence.RetiredSchema && receipt.RequestId == request && receipt.BrokerState == "Absent" && receipt.DriverState == "Absent" && receipt.WorkerState == "Absent" && receipt.PersistedState == "Stopped", "retired raw receipt binds schema/nonce/absent states and existing runtime evidence");
        using (var doc = JsonDocument.Parse(json))
            Check(doc.RootElement.EnumerateObject().Count() == 17 && !doc.RootElement.TryGetProperty("Quiescence", out _) && !doc.RootElement.TryGetProperty("ExpectedStartType", out _), "retired JSON has exactly legacy fields with no wrapper or extra properties");
        Refuse(() => ExperimentalQuiescence.ParseReceipt(bytes), "legacy raw parser rejects retired schema/state");
        Refuse(() => ExperimentalQuiescence.ParseDisabledReceipt(bytes), "disabled parser rejects retired raw format");
        foreach (string bad in new[]
        {
            json.Replace(ExperimentalQuiescence.RetiredSchema, ExperimentalQuiescence.Schema),
            json.Replace("\"BrokerState\":\"Absent\"", "\"BrokerState\":\"Stopped\""), json.Replace("\"DriverState\":\"Absent\"", "\"DriverState\":\"Stopped\""),
            json.Replace("\"DeviceEndpointAbsent\":true", "\"DeviceEndpointAbsent\":false"), json.Replace("\"ResultKnown\":true", "\"ResultKnown\":false"),
            json.Replace("\"Schema\":", "\"schema\":"), json[..^1] + ",\"Unknown\":true}", json.Replace("\"Schema\":", "\"Schema\":\"duplicate\",\"Schema\":"),
            json.Replace("\"RequestId\":\"" + request.ToString("D") + "\"", "\"RequestId\":\"" + Guid.Empty.ToString("D") + "\"")
        }) Refuse(() => ExperimentalQuiescence.ParseRetiredReceipt(Encoding.UTF8.GetBytes(bad)), "retired parser rejects schema/state/false/case/unknown/duplicate/empty-request evidence");
        foreach (string[] invalid in new string[][] { [], [ExperimentalQuiescence.RetiredMode], [ExperimentalQuiescence.RetiredMode, Guid.Empty.ToString("D")], [ExperimentalQuiescence.RetiredMode, request.ToString("N")], [ExperimentalQuiescence.RetiredMode, request.ToString("D"), "AppRoute"], [ExperimentalQuiescence.RetiredMode, "bad"], [ExperimentalQuiescence.Mode, request.ToString("D")], [ExperimentalQuiescence.DisabledMode, request.ToString("D")] })
        {
            var unused = new Probe(); var sink = new StringWriter();
            Check(await ExperimentalQuiescence.RunRetiredAsync(invalid, unused, sink, new StringWriter()) == 2 && unused.Calls == 0 && sink.ToString() == "", "retired CLI refuses invalid args/other modes/arbitrary service names before probing");
        }
        foreach (var native in new[]
        {
            good.Native with { BrokerOpenError = null }, good.Native with { DriverOpenError = 1072 }, good.Native with { BrokerOpenError = 5 },
            good.Native with { BrokerState = 1 }, good.Native with { DriverState = 1 }, good.Native with { ConfigurationsMatch = true },
            good.Native with { ProcessSnapshotComplete = false }, good.Native with { OtherFixedImageProcessPresent = true }, good.Native with { AmbiguousProcess = true },
            good.Native with { WorkerMutexAbsent = false }, good.Native with { EndpointQueryError = 0 }, good.Native with { EndpointQueryError = 5 },
            good.Native with { ProviderResult = 0 }, good.Native with { SublayerResult = 5 }, good.Native with { CalloutResults = [ExperimentalQuiescence.CalloutNotFound] }, good.Native with { CalloutResults = [0, 0, 0, 0] }
        }) await Deny(new Probe { Native = native }, "retired path refuses ambiguous SCM/process/mutex/DOS/WFP evidence");
        await Deny(new Probe { DeniedIdentity = true }, "SYSTEM/protected installation failure refuses receipt");
        foreach (var install in new[] { good.Install with { InstallRoot = @"C:\Other" }, good.Install with { Image = @"C:\Other\AppRoute.Service.exe" }, good.Install with { OwnerSid = "" }, good.Install with { MarkerHash = "bad" }, good.Install with { ManifestHash = "bad" }, good.Install with { WorkerMutex = "other" } })
            await Deny(new Probe { Install = install }, "retired observation retains fixed root/apphost/owner/hash/mutex binding");
        foreach (var runtime in new[] { good.Runtime with { PersistedState = "Unknown" }, good.Runtime with { Files = [] }, good.Runtime with { Directories = [] }, good.Runtime with { Files = [new("runtime/foreign.db", new('A',64),4096)] } })
            await Deny(new Probe { Runtime = runtime }, "retired observation retains closed known database/inventory requirements");
        await Deny(new Probe { DeniedRuntime = true }, "runtime owner/ACL verification failure refuses receipt");
        Refuse(() => ExperimentalQuiescence.ValidateNative(good.Native), "legacy/demand validator refuses absence-only evidence");
        Refuse(() => ExperimentalQuiescence.ValidateRetiredNative(good.Native with { BrokerState = 1, DriverState = 1, ConfigurationsMatch = true, BrokerOpenError = null, DriverOpenError = null }), "stopped demand/disabled evidence cannot become retired evidence");

        var original = new TaskCompletionSource<ExperimentalQuiescenceReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expiry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<ExperimentalQuiescenceReceipt>? queued = null; int submissions = 0;
        var lateProbe = new Probe(); var lateOutput = new StringWriter(); var notices = new NoticeWriter();
        var hooks = new QuiescenceRunTestHooks(new Clock(), work => { submissions++; queued = work; return original.Task; }, _ => expiry.Task, () => TimeSpan.FromSeconds(21));
        Task<int> pending = ExperimentalQuiescence.RunRetiredAsync(args, lateProbe, lateOutput, notices, testHooks: hooks);
        expiry.SetResult(); await notices.First.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!pending.IsCompleted && lateProbe.Calls == 0 && submissions == 1 && lateOutput.ToString() == "", "retired deadline retains original queued operation without retry or success");
        original.SetResult(queued!());
        Check(await pending.WaitAsync(TimeSpan.FromSeconds(3)) == 1 && lateOutput.ToString() == "" && notices.Lines == 2 && submissions == 1, "late retired success cannot escape timeout and original operation is retained");
        Console.WriteLine($"ALL {passed} RETIRED QUIESCENCE CHECKS PASSED; memory/fake probes only; no native, DB, network or device operations.");
        return passed;

        async Task Deny(Probe probe, string label)
        {
            var sink = new StringWriter();
            Check(await ExperimentalQuiescence.RunRetiredAsync(args, probe, sink, new StringWriter()) == 1 && sink.ToString() == "", label);
        }
    }
    private sealed class Clock : IQuiescenceClock { public long Timestamp => 0; public long Frequency => 1; }
    private sealed class NoticeWriter : StringWriter
    {
        internal TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Lines;
        public override void WriteLine(string? value) { Lines++; First.TrySetResult(); }
    }
    private sealed class Probe : IQuiescenceProbe
    {
        private const string Owner = "S-1-5-21-101-202-303-1001";
        internal QuiescenceInstallation Install { get; init; } = new(Owner, BrokerInstallation.ExpectedRoot, Path.Combine(BrokerInstallation.ExpectedRoot, "AppRoute.Service.exe"), Path.Combine(BrokerInstallation.ExpectedRoot, "driver", "AppRoute.sys"), @"Global\AppRoute.Experimental.Worker." + Owner, new('A',64), new('B',64));
        internal QuiescenceNativeEvidence Native { get; init; } = new(0,0,false,true,false,false,true,2,ExperimentalQuiescence.ProviderNotFound,ExperimentalQuiescence.SublayerNotFound,[ExperimentalQuiescence.CalloutNotFound,ExperimentalQuiescence.CalloutNotFound,ExperimentalQuiescence.CalloutNotFound,ExperimentalQuiescence.CalloutNotFound],1060,1060);
        internal QuiescenceRuntimeEvidence Runtime { get; init; } = new("Stopped", [new("runtime/experiment.db", new('C',64),4096)], ["runtime"]);
        internal bool DeniedIdentity { get; init; }
        internal bool DeniedRuntime { get; init; }
        internal int Calls;
        public QuiescenceInstallation VerifyInstallationReadOnly() { Calls++; if (DeniedIdentity) throw new UnauthorizedAccessException(); return Install; }
        public QuiescenceNativeEvidence ObserveNative(QuiescenceInstallation install) { Calls++; return Native; }
        public QuiescenceRuntimeEvidence ObserveRuntimeReadOnly(QuiescenceInstallation install) { Calls++; if (DeniedRuntime) throw new UnauthorizedAccessException(); return Runtime; }
    }
}
