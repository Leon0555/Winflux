using System.Text;
using System.Text.Json;
using AppRoute.Service;

internal static class DisabledQuiescenceChecks
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label) { if (!condition) throw new Exception("FAILED: " + label); passed++; Console.WriteLine("PASS " + label); }
        void Refuse(Action action, string label)
        {
            bool refused = false;
            try { action(); } catch (Exception e) when (e is InvalidDataException or JsonException or UnauthorizedAccessException) { refused = true; }
            Check(refused, label);
        }
        Guid request = Guid.NewGuid(); string[] args = [ExperimentalQuiescence.DisabledMode, request.ToString("D")];
        var output = new StringWriter(); var error = new StringWriter(); var good = new Probe();
        Check(await ExperimentalQuiescence.RunDisabledAsync(args, good, output, error) == 0 && error.ToString() == "" && good.Calls == 3, "Disabled+Stopped complete fake evidence emits one successful wrapper");
        string json = output.ToString().Trim();
        var wrapper = ExperimentalQuiescence.ParseDisabledReceipt(Encoding.UTF8.GetBytes(json));
        Check(wrapper.Schema == ExperimentalQuiescence.DisabledSchema && wrapper.ExpectedStartType == 4 && wrapper.Quiescence.RequestId == request && wrapper.Quiescence.Schema == ExperimentalQuiescence.Schema, "distinct wrapper binds expected start type and unchanged inner receipt/nonce");
        using (var doc = JsonDocument.Parse(json))
        {
            Check(doc.RootElement.EnumerateObject().Count() == 3 && !doc.RootElement.TryGetProperty("ResultKnown", out _) && doc.RootElement.GetProperty("Quiescence").GetProperty("ResultKnown").GetBoolean(), "disabled output has exactly Schema/ExpectedStartType/Quiescence");
            Check(ExperimentalQuiescence.ParseReceipt(Encoding.UTF8.GetBytes(doc.RootElement.GetProperty("Quiescence").GetRawText())).RequestId == request, "inner quiescence retains existing strict format");
        }
        Refuse(() => ExperimentalQuiescence.ParseReceipt(Encoding.UTF8.GetBytes(json)), "disabled wrapper cannot be consumed as legacy raw receipt");
        foreach (string bad in new[] { json.Replace("\"ExpectedStartType\":4", "\"ExpectedStartType\":3"), json.Replace(ExperimentalQuiescence.DisabledSchema, ExperimentalQuiescence.Schema), json.Replace("\"ResultKnown\":true", "\"ResultKnown\":false"), json[..^1] + ",\"Unknown\":true}", json.Replace("\"ExpectedStartType\":4", "\"ExpectedStartType\":4,\"ExpectedStartType\":4"), json.Replace("\"Quiescence\":", "\"quiescence\":"), json.Replace("\"Quiescence\":{", "\"Quiescence\":{\"OwnerSid\":\"duplicate\",") })
            Refuse(() => ExperimentalQuiescence.ParseDisabledReceipt(Encoding.UTF8.GetBytes(bad)), "disabled parser rejects wrong schema/start/inner evidence/unknown/case/duplicate fields");
        foreach (string[] invalid in new string[][] { [], [ExperimentalQuiescence.DisabledMode], [ExperimentalQuiescence.DisabledMode, Guid.Empty.ToString("D")], [ExperimentalQuiescence.DisabledMode, request.ToString("N")], [ExperimentalQuiescence.DisabledMode, request.ToString("D"), "--extra"], [ExperimentalQuiescence.Mode, request.ToString("D")], [ExperimentalQuiescence.DisabledMode, "bad"] })
        {
            var unused = new Probe(); var sink = new StringWriter();
            Check(await ExperimentalQuiescence.RunDisabledAsync(invalid, unused, sink, new StringWriter()) == 2 && unused.Calls == 0 && sink.ToString() == "", "disabled arguments refuse before probing");
        }
        var oldSink = new StringWriter(); var oldUnused = new Probe();
        Check(await ExperimentalQuiescence.RunAsync(args, oldUnused, oldSink, new StringWriter()) == 2 && oldUnused.Calls == 0 && oldSink.ToString() == "", "legacy CLI refuses disabled mode arguments");

        foreach (uint start in new uint[] { 0, 1, 2, 3, 5 })
        {
            await Deny(new Probe { BrokerStart = start }, "disabled path refuses any broker start other than exactly 4");
            await Deny(new Probe { DriverStart = start }, "disabled path refuses any driver start other than exactly 4");
        }
        await Deny(new Probe { BrokerType = 1 }, "wrong broker service type refused");
        await Deny(new Probe { DriverType = 16 }, "wrong driver service type refused");
        await Deny(new Probe { BrokerAccount = "OtherSystem" }, "wrong broker account refused");
        await Deny(new Probe { WrongBrokerImage = true }, "wrong broker image/arguments refused");
        await Deny(new Probe { WrongDriverImage = true }, "wrong driver image refused");
        await Deny(new Probe { IdentityDenied = true }, "failed SYSTEM/installation identity verification produces no receipt");
        foreach (var install in new[] { good.Install with { InstallRoot = @"C:\Wrong" }, good.Install with { MarkerHash = "bad" }, good.Install with { ManifestHash = "bad" }, good.Install with { WorkerMutex = "other" }, good.Install with { OwnerSid = "" } })
            await Deny(new Probe { Install = install }, "unconfirmed installation identity/configuration refused");
        foreach (var native in new[] { good.Native with { BrokerState = 4 }, good.Native with { DriverState = 3 }, good.Native with { ConfigurationsMatch = false }, good.Native with { ProcessSnapshotComplete = false }, good.Native with { OtherFixedImageProcessPresent = true }, good.Native with { AmbiguousProcess = true }, good.Native with { WorkerMutexAbsent = false }, good.Native with { EndpointQueryError = 5 }, good.Native with { ProviderResult = 0 }, good.Native with { SublayerResult = 0 }, good.Native with { CalloutResults = [0, 0, 0, 0] } })
            await Deny(new Probe { Native = native }, "disabled path retains strict state/process/mutex/DOS/WFP absence checks");
        await Deny(new Probe { Runtime = good.Runtime with { PersistedState = "Unknown" } }, "unknown database state refused");
        await Deny(new Probe { Runtime = good.Runtime with { Files = [] } }, "missing existing database refused");

        BrokerWindowsServices.ValidateConfiguration(16, 3, Probe.BrokerImage, "LocalSystem", 16, Probe.BrokerImage, "LocalSystem");
        BrokerWindowsServices.ValidateConfiguration(1, 3, @"\??\" + good.Install.DriverImage, null, 1, good.Install.DriverImage);
        Check(true, "unchanged SCM validation default accepts only demand-start broker/driver including driver path normalization");
        Refuse(() => BrokerWindowsServices.ValidateConfiguration(16, 4, Probe.BrokerImage, "LocalSystem", 16, Probe.BrokerImage, "LocalSystem"), "legacy default refuses disabled broker");
        Refuse(() => BrokerWindowsServices.ValidateConfiguration(1, 4, good.Install.DriverImage, null, 1, good.Install.DriverImage), "legacy default refuses disabled driver");
        Refuse(() => BrokerWindowsServices.ValidateConfiguration(1, 4, good.Install.DriverImage, null, 1, good.Install.DriverImage, expectedStartType: 2), "no arbitrary expected-start policy accepted");

        var late = new Probe(); var lateOutput = new StringWriter();
        Check(await ExperimentalQuiescence.RunDisabledAsync(args, late, lateOutput, new StringWriter(), TimeSpan.Zero) == 1 && lateOutput.ToString() == "", "disabled path inherits deadline refusal and cannot emit late success");
        Console.WriteLine($"ALL {passed} DISABLED QUIESCENCE CHECKS PASSED; all identity/SCM/native/database evidence faked; no native or network operations.");
        return passed;

        async Task Deny(Probe probe, string label)
        {
            var sink = new StringWriter();
            Check(await ExperimentalQuiescence.RunDisabledAsync(args, probe, sink, new StringWriter()) == 1 && sink.ToString() == "", label);
        }
    }

    private sealed class Probe : IQuiescenceProbe
    {
        private const string Owner = "S-1-5-21-101-202-303-1001";
        internal static string BrokerImage => $"\"{Path.Combine(BrokerInstallation.ExpectedRoot, "AppRoute.Service.exe")}\" {BrokerInstallation.ServiceMode} \"{Path.Combine(BrokerInstallation.ExpectedRoot, "owner-config.json")}\"";
        internal QuiescenceInstallation Install { get; init; } = new(Owner, BrokerInstallation.ExpectedRoot, Path.Combine(BrokerInstallation.ExpectedRoot, "AppRoute.Service.exe"), Path.Combine(BrokerInstallation.ExpectedRoot, "driver", "AppRoute.sys"), @"Global\AppRoute.Experimental.Worker." + Owner, new('A',64), new('B',64));
        internal QuiescenceNativeEvidence Native { get; init; } = new(1,1,true,true,false,false,true,2,ExperimentalQuiescence.ProviderNotFound,ExperimentalQuiescence.SublayerNotFound,[ExperimentalQuiescence.CalloutNotFound,ExperimentalQuiescence.CalloutNotFound,ExperimentalQuiescence.CalloutNotFound,ExperimentalQuiescence.CalloutNotFound]);
        internal QuiescenceRuntimeEvidence Runtime { get; init; } = new("Stopped", [new("runtime/experiment.db", new('C',64),4096)], ["runtime"]);
        internal uint BrokerStart { get; init; } = 4;
        internal uint DriverStart { get; init; } = 4;
        internal uint BrokerType { get; init; } = 16;
        internal uint DriverType { get; init; } = 1;
        internal string BrokerAccount { get; init; } = "LocalSystem";
        internal bool WrongBrokerImage { get; init; }
        internal bool WrongDriverImage { get; init; }
        internal bool IdentityDenied { get; init; }
        internal int Calls;
        public QuiescenceInstallation VerifyInstallationReadOnly()
        { Calls++; if (IdentityDenied) throw new UnauthorizedAccessException(); return Install; }
        public QuiescenceNativeEvidence ObserveNative(QuiescenceInstallation install)
        {
            Calls++;
            BrokerWindowsServices.ValidateConfiguration(BrokerType, BrokerStart, WrongBrokerImage ? "other" : BrokerImage, BrokerAccount, 16, BrokerImage, "LocalSystem", 4);
            BrokerWindowsServices.ValidateConfiguration(DriverType, DriverStart, WrongDriverImage ? "other" : install.DriverImage, null, 1, install.DriverImage, expectedStartType: 4);
            return Native;
        }
        public QuiescenceRuntimeEvidence ObserveRuntimeReadOnly(QuiescenceInstallation install) { Calls++; return Runtime; }
    }
}
