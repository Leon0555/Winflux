using System.Buffers.Binary;
using System.Text;
using AppRoute.Service;

internal static class ExperimentalDriverChecks
{
    public static int Run()
    {
        int passed = 0;
        void Check(bool value, string label) { if (!value) throw new Exception("FAILED: " + label); passed++; Console.WriteLine("PASS " + label); }
        void Reject<T>(Action action, string label) where T : Exception { try { action(); } catch (T) { Check(true, label); return; } throw new Exception("FAILED: " + label); }
        var app = DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\tests\a.exe" + '\0'));
        var policy = new ExperimentalDriverPolicy([1, 1, 0, 0, 0, 0, 0, 5, 18, 0, 0, 0], [new(DriverRuleAction.Direct, app)]);
        var query = new DriverRequest(DriverCommand.Query, 0x0102030405060708);
        byte[] q = ExperimentalDriverWire.Encode(query);
        Check(q.Length == 48 && Convert.ToHexString(q[..24]) == "415252310100010030000000010000000807060504030201" && q[24..].All(b => b == 0), "independent query header vector, little-endian ID, zero fields");
        Check(ExperimentalDriverWire.Ioctl == ((0x8337u << 16) | (3u << 14) | (0x800u << 2)), "IOCTL calculation is 0x8337E000");
        var stageRequest = new DriverRequest(DriverCommand.Stage, 9, 0x1122334455667788, 0x1122334455667789, policy);
        byte[] stage = ExperimentalDriverWire.Encode(stageRequest);
        Check(stage.Length == 33176 && U32(stage, 8) == 33176 && U32(stage, 12) == 2 && U64(stage, 24) == stageRequest.ExpectedRevision && U64(stage, 32) == stageRequest.Revision && U32(stage, 40) == 3 && U32(stage, 44) == 0, "Stage header size/revisions/test-only flag");
        Check(U32(stage, 48) == 1 && U32(stage, 52) == 12 && stage.AsSpan(56, 12).SequenceEqual(policy.OwnerSid) && stage.AsSpan(68, 60).ToArray().All(b => b == 0), "SID length, exact binary SID and zero tail/reserved");
        Check(stage.AsSpan(128, 24).ToArray().All(b => b == 0) && U32(stage, 152) == 1 && U32(stage, 156) == app.NtPath.Length * 2 && Encoding.Unicode.GetString(stage, 160, app.NtPath.Length * 2) == app.NtPath, "Direct rule encoding and absent relay binding");
        int usedEnd = 160 + app.NtPath.Length * 2;
        Check(stage[usedEnd..].All(b => b == 0), "rule NUL padding plus all unused rule slots are zero");
        var proxy = policy with { Rules = [new(DriverRuleAction.Proxy, app)], Relay = new(123, 0x1122334455667788, 10001, 0) };
        byte[] proxyBytes = ExperimentalDriverWire.Encode(new(DriverCommand.Stage, 1, 0, 1, proxy));
        Check(U64(proxyBytes, 128) == 123 && U64(proxyBytes, 136) == 0x1122334455667788 && U16(proxyBytes, 144) == 10001 && U16(proxyBytes, 146) == 0 && U32(proxyBytes, 148) == 0 && U32(proxyBytes, 152) == 3, "Proxy binding uses raw FILETIME and host-order IPv4 port and zero IPv6 port (fixture only)");
        var maxPolicy = new ExperimentalDriverPolicy([1, 15, 0, 0, 0, 0, 0, 5, .. new byte[60]], Enumerable.Repeat(new ExperimentalDriverRule(DriverRuleAction.Direct, app), 32).ToArray());
        Check(ExperimentalDriverWire.Encode(new(DriverCommand.Stage, 1, 0, 1, maxPolicy)).Length == 33176, "maximum SID and 32-rule bounds accepted");
        var maxPath = DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\" + new string('a', 503) + '\0'));
        byte[] maximumPath = ExperimentalDriverWire.Encode(new(DriverCommand.Stage, 1, 0, 1, policy with { Rules = [new(DriverRuleAction.Direct, maxPath)] }));
        Check(U32(maximumPath, 156) == 1022 && maximumPath[1182] == 0 && maximumPath[1183] == 0, "511-unit path has exact 1022 bytes and final UTF-16 NUL");
        Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new(DriverCommand.Stage, 1, 0, 1, policy with { Rules = [] })), "empty rules rejected");
        Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new(DriverCommand.Stage, 1, 0, 1, maxPolicy with { Rules = [.. maxPolicy.Rules, maxPolicy.Rules[0]] })), "33 rules rejected");
        foreach (byte[] sid in new byte[][] { [], [2, 0, 0, 0, 0, 0, 0, 5], [1, 16, .. new byte[66]], [1, 2, 0, 0, 0, 0, 0, 5], [1, 0, 0, 0, 0, 0, 0, 5, 0] })
            Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new(DriverCommand.Stage, 1, 0, 1, policy with { OwnerSid = sid })), "invalid SID revision/count/length rejected");
        Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new(DriverCommand.Stage, 1, 0, 1, proxy with { Relay = proxy.Relay! with { PortV6 = 10002 } })), "nonzero V6 listener rejected for IPv4-only ABI");
        Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new(DriverCommand.Stage, 1, 0, 1, policy with { Relay = proxy.Relay })), "relay fields forbidden without Proxy");
        Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new(DriverCommand.Query, 0)), "zero request ID rejected");
        Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new((DriverCommand)6, 1)), "unknown command rejected");
        Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new(DriverCommand.Stage, 1, 2, 2, policy)), "nonincreasing Stage revision rejected");
        Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new(DriverCommand.Query, 1, 1)), "Query revisions must be zero");
        Reject<ArgumentException>(() => ExperimentalDriverWire.Encode(new(DriverCommand.Stop, 1, 1, 2)), "Stop must address actual revision");
        foreach (string bad in new[] { @"C:\test.exe", @"\Device\test.exe", @"\device\foo\..\a.exe", @"\device\foo\*.exe", @"\device\foo\a" + '\0' + ".exe", @"\device\" + new string('x', 504) })
            Reject<InvalidDataException>(() => DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(bad + '\0')), "application-ID path grammar/bounds");
        Reject<InvalidDataException>(() => DriverApplicationId.FromNativeBlob([0, 1, 0]), "odd app-ID blob rejected");
        Reject<InvalidDataException>(() => DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(app.NtPath)), "native app-ID requires terminator");
        byte[] invalidUtf = Encoding.Unicode.GetBytes(app.NtPath + '\0'); invalidUtf[16] = 0; invalidUtf[17] = 0xD8;
        Reject<InvalidDataException>(() => DriverApplicationId.FromNativeBlob(invalidUtf), "invalid UTF-16 app-ID rejected");

        byte[] validReply = Reply(q, 0, ExperimentalDriverState.Idle);
        Check(ExperimentalDriverWire.Decode(validReply, query) is { Revision: 0, OperationStatus: 0, Capabilities: 3 }, "independent 72-byte Query reply decoded");
        foreach ((int offset, byte value) in new (int, byte)[] { (0, 0), (4, 2), (6, 0), (8, 71), (12, 2), (16, 0), (24, 1), (40, 1), (44, 1), (52, 4), (56, 0), (56, 7), (60, 1) })
        {
            byte[] bad = validReply.ToArray(); bad[offset] = value;
            Reject<InvalidDataException>(() => ExperimentalDriverWire.Decode(bad, query), $"invalid reply field at {offset} rejected");
        }
        Reject<InvalidDataException>(() => ExperimentalDriverWire.Decode(validReply[..71], query), "truncated reply rejected");
        Reject<InvalidDataException>(() => ExperimentalDriverWire.Decode([.. validReply, 0], query), "oversized reply rejected");
        Reject<InvalidDataException>(() => ExperimentalDriverWire.Decode(Reply(q, 0, ExperimentalDriverState.Experimental), query), "Experimental at zero revision rejected");
        Reject<InvalidDataException>(() => ExperimentalDriverWire.Decode(Reply(q, 4, ExperimentalDriverState.Experimental, staged: 4), query), "staged revision must exceed actual revision");
        Reject<InvalidDataException>(() => ExperimentalDriverWire.Decode(Reply(q, 0, ExperimentalDriverState.Staged), query), "Staged state requires candidate");
        var failed = ExperimentalDriverWire.Decode(Reply(q, 7, ExperimentalDriverState.Stopped, status: 0xC0000059), query);
        Reject<DriverOperationException>(() => ExperimentalDriverWire.ValidateAcknowledgment(failed, query), "valid transport with failed operation NTSTATUS rejected");
        Reject<DriverOperationException>(() => ExperimentalDriverWire.ValidateAcknowledgment(failed with { OperationStatus = 0x40000001 }, query), "unrecognized informational NTSTATUS is not an acknowledgment");

        DriverDeviceAuthorization.Validate(true, "S-1-5-18", false); Check(true, "pure SYSTEM authorization gate accepts nonimpersonating SYSTEM");
        Reject<InvalidOperationException>(() => WindowsExperimentalDriverDevice.OpenForIsolatedTesting(), "real device factory disabled before any device open");
        Reject<UnauthorizedAccessException>(() => DriverDeviceAuthorization.Validate(true, "S-1-5-32-544", false), "administrator SID does not substitute for SYSTEM");
        Reject<UnauthorizedAccessException>(() => DriverDeviceAuthorization.Validate(true, "S-1-5-18", true), "thread impersonation forbidden even with SYSTEM identity");
        Reject<UnauthorizedAccessException>(() => DriverDeviceAuthorization.Validate(true, null, false), "missing process SID rejected");

        using (var fake = new FakeTransport())
        using (var session = new ExperimentalDriverControlSession(fake))
        {
            Reject<InvalidOperationException>(() => session.Stage(policy, 0, 1), "mutation requires a confirmed Query");
            session.Query();
            Reject<InvalidOperationException>(() => session.Activate(0, 1), "unowned staged candidate cannot activate");
            session.Stage(policy, 0, 1); session.Abort(0, 1); session.Stage(policy, 0, 2); session.Activate(0, 2); session.Stop(2);
            Check(fake.Commands.SequenceEqual(new[] { DriverCommand.Query, DriverCommand.Stage, DriverCommand.Abort, DriverCommand.Stage, DriverCommand.Activate, DriverCommand.Stop }) && session.LastObservation is { Revision: 2, State: ExperimentalDriverState.Stopped } && !session.ForwardingPermitted, "fake Query/Stage/Abort/Activate/Stop transitions; never authorizes relay");
            Reject<InvalidOperationException>(() => session.Stop(0), "local stale revision fails without transport");
        }
        foreach (bool applied in new[] { false, true })
        {
            using var fake = new FakeTransport { FailStageTransport = true, ApplyFailedStage = applied };
            using var session = new ExperimentalDriverControlSession(fake);
            session.Query(); Reject<DriverOutcomeUnknownException>(() => session.Stage(policy, 0, 1), "transport failure creates uncertain intent");
            int calls = fake.Commands.Count;
            Reject<InvalidOperationException>(() => session.Stage(policy, 0, 1), "uncertain Stage is never blindly retried");
            Check(fake.Commands.Count == calls && session.UncertainMutation is { RequestSha256.Length: 64 }, "uncertain intent retains bounded fingerprint and no retry");
            var result = session.ReconcileUncertainMutation();
            Check(result.Kind == (applied ? DriverReconciliationKind.RequestedStateObserved : DriverReconciliationKind.PriorRevisionObserved) && fake.Commands.Last() == DriverCommand.Query && !session.ForwardingPermitted, "one explicit Query reconciles observed state without claiming activation proof");
            Reject<InvalidOperationException>(() => session.Activate(0, 1), "revision-only reconciliation cannot authorize Activate");
        }
        foreach (DriverCommand command in new[] { DriverCommand.Activate, DriverCommand.Abort, DriverCommand.Stop })
        {
            using var fake = new FakeTransport { FailCommand = command };
            using var session = new ExperimentalDriverControlSession(fake); session.Query(); session.Stage(policy, 0, 1);
            void Mutation() { if (command == DriverCommand.Activate) session.Activate(0, 1); else if (command == DriverCommand.Abort) session.Abort(0, 1); else session.Stop(0); }
            Reject<DriverOutcomeUnknownException>(Mutation, $"{command} transport uncertainty quarantined");
            int calls = fake.Commands.Count;
            Reject<InvalidOperationException>(Mutation, $"{command} never blindly retried");
            var reconciliation = session.ReconcileUncertainMutation();
            Check(fake.Commands.Count == calls + 1 && fake.Commands.Last() == DriverCommand.Query && reconciliation.Kind == DriverReconciliationKind.Unresolved && !session.ForwardingPermitted, $"{command} unresolved state only triggers Query and refuses forward");
        }
        using (var fake = new FakeTransport { StageStatus = 0xC000009A })
        using (var session = new ExperimentalDriverControlSession(fake))
        {
            session.Query(); Reject<DriverOperationException>(() => session.Stage(policy, 0, 1), "operation failure distinct from transport unknown");
            Check(session.UncertainMutation is null && session.LastObservation?.Revision == 0, "definite driver operation failure preserves actual revision");
        }
        foreach (int fault in new[] { 1, 2, 3, 4 })
        {
            using var fake = new FakeTransport { MalformedStage = fault };
            using var session = new ExperimentalDriverControlSession(fake); session.Query();
            Reject<DriverOutcomeUnknownException>(() => session.Stage(policy, 0, 1), "malformed mutation reply quarantined");
            Check(session.UncertainMutation is not null && session.LastObservation is null && !session.ForwardingPermitted, "malformed ack cannot authorize forward");
        }
        using (var fake = new FakeTransport { FailStageTransport = true, FailReconciliation = true })
        using (var session = new ExperimentalDriverControlSession(fake))
        {
            session.Query(); Reject<DriverOutcomeUnknownException>(() => session.Stage(policy, 0, 1), "lost mutation before failed Query");
            Reject<IOException>(() => session.ReconcileUncertainMutation(), "failed reconciliation remains blocked");
            Check(session.UncertainMutation is not null && !session.ForwardingPermitted, "no proof means no forwarding");
        }
        using (var fake = new FakeTransport())
        {
            var session = new ExperimentalDriverControlSession(fake); session.Dispose();
            Reject<ObjectDisposedException>(() => session.Query(), "disposed session cannot dispatch"); Check(fake.Disposed, "session owns and closes transport");
        }

        // Native WFP app-ID lookup is user-mode/read-only, NOT driver open or IOCTL execution.
        var actual = WindowsDriverApplicationIds.Resolve(Environment.ProcessPath!);
        Check(actual.NtPath.StartsWith(@"\device\", StringComparison.Ordinal) && actual.NtPath.EndsWith(".exe", StringComparison.Ordinal), "actual FwpmGetAppIdFromFileName0 agrees with opened file NT path");
        Console.WriteLine($"ALL {passed} DRIVER CONTROL CHECKS PASSED; mutation/DeviceIoControl replies are fakes; no real driver IOCTL executed.");
        return passed;
    }

    private static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
    private static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    private static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o));
    // Independent reply builder with no production encoder: models actual Driver.cpp echo behavior.
    private static byte[] Reply(byte[] request, ulong actual, ExperimentalDriverState state, ulong staged = 0, uint status = 0)
    {
        byte[] data = new byte[72]; request.AsSpan(0, 48).CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 72); BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(32), actual);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(40), 0); BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(48), status);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(52), (uint)state); BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(56), 3);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(64), staged); return data;
    }
    private sealed class FakeTransport : IExperimentalDriverTransport
    {
        private ulong actual, staged;
        private ExperimentalDriverState state;
        public bool FailStageTransport { get; init; }
        public DriverCommand? FailCommand { get; init; }
        public bool ApplyFailedStage { get; init; }
        public bool FailReconciliation { get; init; }
        public uint StageStatus { get; init; }
        public int MalformedStage { get; init; }
        public bool Disposed { get; private set; }
        public List<DriverCommand> Commands { get; } = [];
        public DriverTransportResult Exchange(byte[] request)
        {
            var command = (DriverCommand)U32(request, 12); Commands.Add(command);
            if (FailCommand == command) return new(false, 31, [], 0);
            if (command == DriverCommand.Query && Commands.Count > 1 && FailReconciliation) return new(false, 31, [], 0);
            if (command == DriverCommand.Stage && FailStageTransport)
            {
                if (ApplyFailedStage) { staged = U64(request, 32); state = ExperimentalDriverState.Staged; }
                return new(false, 31, [], 0);
            }
            if (command == DriverCommand.Stage && StageStatus == 0) { staged = U64(request, 32); if (state == ExperimentalDriverState.Idle) state = ExperimentalDriverState.Staged; }
            if (command == DriverCommand.Activate) { actual = U64(request, 32); staged = 0; state = ExperimentalDriverState.Experimental; }
            if (command == DriverCommand.Abort) { staged = 0; if (actual == 0) state = ExperimentalDriverState.Idle; }
            if (command == DriverCommand.Stop) { staged = 0; state = ExperimentalDriverState.Stopped; }
            byte[] reply = Reply(request, actual, state, staged, command == DriverCommand.Stage ? StageStatus : 0);
            if (command == DriverCommand.Stage && MalformedStage != 0)
            {
                if (MalformedStage == 1) reply[16] ^= 1;
                if (MalformedStage == 2) reply[56] = 7;
                if (MalformedStage == 3) BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(64), 2);
                if (MalformedStage == 4) return new(true, 0, reply, 71);
            }
            return new(true, 0, reply, 72);
        }
        public void Dispose() => Disposed = true;
    }
}
