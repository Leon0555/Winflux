using System.Buffers.Binary;
using System.Text;

namespace AppRoute.Service;

public enum DriverCommand : uint
{
    Query = 1, Stage = 2, Activate = 3, Abort = 4, Stop = 5
}
public enum DriverRuleAction : uint
{
    Direct = 1, Block = 2, Proxy = 3
}
public enum ExperimentalDriverState : uint
{
    Idle = 0, Staged = 1, Experimental = 2, Stopped = 3
}
public sealed record ExperimentalDriverRule(DriverRuleAction Action, DriverApplicationId ApplicationId);
public sealed record DriverRelayBinding(uint ProcessId, ulong CreationFileTime, ushort PortV4, ushort PortV6);
// Deliberately separate from production Profile: no lossy conversion of bypass/lock/matching semantics.
public sealed record ExperimentalDriverPolicy(byte[] OwnerSid, IReadOnlyList<ExperimentalDriverRule> Rules, DriverRelayBinding? Relay = null);
public sealed record DriverRequest(
    DriverCommand Command,
    ulong RequestId,
    ulong ExpectedRevision = 0,
    ulong Revision = 0,
    ExperimentalDriverPolicy? Policy = null,
    Guid PublicationId = default);
public sealed record ExperimentalDriverReply(
    uint OperationStatus,
    ulong Revision,
    ExperimentalDriverState State,
    uint Capabilities,
    ulong StagedRevision,
    Guid ActivePublicationId = default,
    Guid StagedPublicationId = default);

public static class ExperimentalDriverWire
{
    public const uint Ioctl = 0x8337E000;
    public const int HeaderBytes = 48, StageBytes = 33176, ReplyBytes = 72, RuleBytes = 1032;
    private const uint Magic = 0x31525241;

    public static byte[] Encode(DriverRequest request)
    {
        if (request.PublicationId != Guid.Empty)
            throw new ArgumentException("ABI 1.1 cannot encode a publication token.");
        if (!Enum.IsDefined(request.Command) || request.RequestId == 0)
            throw new ArgumentException("Invalid command or request ID.");
        if (request.Command == DriverCommand.Query && (request.ExpectedRevision != 0 || request.Revision != 0) ||
            request.Command is DriverCommand.Stage or DriverCommand.Activate or DriverCommand.Abort && request.Revision <= request.ExpectedRevision ||
            request.Command == DriverCommand.Stop && request.Revision != request.ExpectedRevision)
            throw new ArgumentException("Invalid request revisions.");
        bool stage = request.Command == DriverCommand.Stage;
        if (stage != (request.Policy is not null))
            throw new ArgumentException("Only Stage carries a policy.");
        byte[] data = new byte[stage ? StageBytes : HeaderBytes]; // All reserved/tail slots start zero.
        U32(data, 0, Magic);
        U16(data, 4, 1);
        U16(data, 6, 1);
        U32(data, 8, (uint)data.Length);
        U32(data, 12, (uint)request.Command);
        U64(data, 16, request.RequestId);
        U64(data, 24, request.ExpectedRevision);
        U64(data, 32, request.Revision);
        U32(data, 40, stage ? 3u : 0);
        if (!stage)
            return data;
        var policy = request.Policy!;
        byte[] sid = policy.OwnerSid?.ToArray() ?? throw new ArgumentException("Owner SID required.");
        if (sid.Length is < 8 or > 68 || sid[0] != 1 || sid[1] > 15 || sid.Length != 8 + 4 * sid[1])
            throw new ArgumentException("Invalid binary SID.");
        var rules = policy.Rules?.ToArray() ?? throw new ArgumentException("Rules required.");
        if (rules.Length is 0 or > 32 || rules.Any(r => r is null || r.ApplicationId is null || !Enum.IsDefined(r.Action)))
            throw new ArgumentException("Invalid rules.");
        bool proxy = rules.Any(r => r.Action == DriverRuleAction.Proxy);
        if (proxy && policy.Relay is not { ProcessId: > 0, CreationFileTime: > 0, PortV4: > 0, PortV6: 0 } || !proxy && policy.Relay is not null)
            throw new ArgumentException("Proxy policies require a real IPv4 listener process binding with PortV6 zero; other policies forbid it.");
        U32(data, 48, (uint)rules.Length);
        U32(data, 52, (uint)sid.Length);
        sid.CopyTo(data, 56);
        if (policy.Relay is { } relay)
        {
            U64(data, 128, relay.ProcessId);
            U64(data, 136, relay.CreationFileTime);
            U16(data, 144, relay.PortV4);
            U16(data, 146, relay.PortV6);
        }
        for (int i = 0; i < rules.Length; i++)
        {
            int offset = 152 + i * RuleBytes;
            byte[] path = Encoding.Unicode.GetBytes(rules[i].ApplicationId.NtPath);
            U32(data, offset, (uint)rules[i].Action);
            U32(data, offset + 4, (uint)path.Length);
            path.CopyTo(data, offset + 8);
        }
        return data;
    }

    public static ExperimentalDriverReply Decode(ReadOnlySpan<byte> data, DriverRequest request)
    {
        if (data.Length != ReplyBytes || R32(data, 0) != Magic || R16(data, 4) != 1 || R16(data, 6) != 1 ||
            R32(data, 8) != ReplyBytes || R32(data, 12) != (uint)request.Command || R64(data, 16) != request.RequestId ||
            R64(data, 24) != request.ExpectedRevision || R32(data, 40) != 0 || R32(data, 44) != 0)
            throw new InvalidDataException("Invalid driver reply envelope.");
        uint status = R32(data, 48), state = R32(data, 52), capabilities = R32(data, 56);
        ulong revision = R64(data, 32), staged = R64(data, 64);
        if (state > 3 || capabilities != 3 || R32(data, 60) != 0 || staged != 0 && staged <= revision ||
            state == (uint)ExperimentalDriverState.Experimental && revision == 0 ||
            state == (uint)ExperimentalDriverState.Idle && (revision != 0 || staged != 0) ||
            state == (uint)ExperimentalDriverState.Staged && (staged == 0 || revision != 0))
            throw new InvalidDataException("Invalid or unsupported driver state/capabilities.");
        return new(status, revision, (ExperimentalDriverState)state, capabilities, staged);
    }

    // For success acknowledgments only. A valid failure reply may report a different actual revision.
    public static void ValidateAcknowledgment(ExperimentalDriverReply reply, DriverRequest request)
    {
        if (reply.OperationStatus != 0)
            throw new DriverOperationException(reply);
        bool valid = request.Command switch
        {
            DriverCommand.Query => true,
            DriverCommand.Stage => reply.Revision == request.ExpectedRevision && reply.StagedRevision == request.Revision,
            DriverCommand.Activate => reply.Revision == request.Revision && reply.StagedRevision == 0 && reply.State == ExperimentalDriverState.Experimental,
            DriverCommand.Abort => reply.Revision == request.ExpectedRevision && reply.StagedRevision == 0,
            DriverCommand.Stop => reply.Revision == request.ExpectedRevision && reply.StagedRevision == 0 && reply.State == ExperimentalDriverState.Stopped,
            _ => false
        };
        if (!valid)
            throw new InvalidDataException("Driver acknowledgment does not match requested transition.");
    }
    private static ushort R16(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b[o..]);
    private static uint R32(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);
    private static ulong R64(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b[o..]);
    private static void U16(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v);
    private static void U32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    private static void U64(byte[] b, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o), v);
}

public sealed class DriverOperationException(ExperimentalDriverReply reply) : IOException($"Driver operation failed with NTSTATUS 0x{reply.OperationStatus:X8}; actual revision {reply.Revision}.")
{
    public ExperimentalDriverReply Reply { get; } = reply;
}
