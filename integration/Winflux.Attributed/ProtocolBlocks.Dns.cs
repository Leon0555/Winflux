using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace AppRoute.Service;

// The DNS bridge and the supplemental blocks use the same immutable resolver list.
// While retiring the bridge we first return to the full non-TCP policy.
internal sealed partial class ProtocolBlocks
{
    internal bool CapturingDns
    {
        get; set;
    }
    private static readonly Guid RemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");
    private static readonly Guid RemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct Range
    {
        [FieldOffset(0)] public uint LowType;
        [FieldOffset(8)] public uint Low;
        [FieldOffset(16)] public uint HighType;
        [FieldOffset(24)] public uint High;
    }

    private static Condition[] Reasons(Pins pins)
    {
        const uint less = 2, greater = 1, notEqual = 10, range = 5;
        const uint u8 = 1, u16 = 2, u32 = 3, rangeType = 0x102;
        static uint Address(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
        var servers = ProtectedDns.Hosts.Keys.Select(Address).Order().ToArray();
        if (servers.Length == 0)
            throw new InvalidDataException("No protected DNS destination.");
        Condition Between(Guid key, uint type, uint lo, uint hi) => new()
        {
            Key = key,
            Match = range,
            Type = rangeType,
            Value = pins.Pin(new Range { LowType = type, HighType = type, Low = lo, High = hi })
        };
        var deny = new List<Condition> {
            new() { Key = IpProtocol, Type = u8, Match = less, Value = 6 },
            Between(IpProtocol, u8, 7, 16),
            new() { Key = IpProtocol, Type = u8, Match = greater, Value = 17 },
            new() { Key = RemotePort, Type = u16, Match = notEqual, Value = 53 },
            new() { Key = RemoteAddress, Type = u32, Match = less, Value = (nint)servers[0] },
            new() { Key = RemoteAddress, Type = u32, Match = greater, Value = (nint)servers[^1] }
        };
        for (int i = 1; i < servers.Length; i++)
            if (servers[i - 1] + 1 < servers[i])
                deny.Add(Between(RemoteAddress, u32, servers[i - 1] + 1, servers[i] - 1));
        return deny.ToArray();
    }

    private bool TryAddGuardedDns(ProtocolBlockClause clause, Condition[] basis, Pins pins, List<ulong> next)
    {
        if (clause.Family != AddressFamily.InterNetwork || clause.RuleAction != DriverRuleAction.Proxy ||
            !CapturingDns)
            return false;
        if (basis.Length != 4 || basis[0].Key != AppId || basis[1].Key != UserId ||
            basis[2].Key != IpProtocol || basis[3].Key != Flags)
            throw new InvalidDataException("unexpected rule");
        // No WFP permit. Block every protocol except TCP and UDP. Block UDP unless both
        // the original resolver address and port match an already guarded destination.
        foreach (var reason in Reasons(pins))
        {
            var udp = new Condition { Key = IpProtocol, Type = 1, Value = 17 };
            Condition[] part = reason.Key == IpProtocol
                ? [basis[0], basis[1], reason, basis[3]]
                : [basis[0], basis[1], udp, reason, basis[3]];
            AddFilter(clause, part, pins, next);
        }
        return true;
    }
}
