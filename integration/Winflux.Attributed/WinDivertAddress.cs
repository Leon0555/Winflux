using System.Buffers.Binary;

namespace AppRoute.Service;

// WinDivert 2.2.2, include/windivert.h. Values are shared with the native library.
internal enum DivertLayer
{
    Network = 0,
    Flow = 2,
    Socket = 3
}

internal enum DivertEvent : byte
{
    FlowEstablished = 1,
    FlowDeleted = 2,
    SocketConnect = 4,
    SocketClose = 7
}

[Flags]
internal enum DivertOpenFlags : ulong
{
    None = 0,
    Sniff = 1,
    ReceiveOnly = 4,
    NoInstall = 16,
    ObserveOnly = Sniff | ReceiveOnly
}

// A view of the existing receive buffer, with no pinning, copies or per-packet allocations.
// Read before the next receive. DNS already snapshots the buffer for asynchronous work.
internal readonly struct WinDivertAddress
{
    // WINDIVERT_ADDRESS has a 16-byte header followed by a 64-byte union.
    private const int Union = 16;
    internal const int Size = Union + 64;
    private const int EventOffset = 9;
    private const int FlagsOffset = 10;

    // FLOW and SOCKET share the layout below. NETWORK uses the same union for two interface indices.
    private const int ProcessOffset = Union + 2 * sizeof(ulong);
    private const int LocalAddress = ProcessOffset + sizeof(uint);
    private const int RemoteAddress = LocalAddress + 4 * sizeof(uint);
    private const int SourcePort = RemoteAddress + 4 * sizeof(uint);
    private const int DestinationPort = SourcePort + sizeof(ushort);

    private const byte Sniffed = 1 << 0;
    private const byte Outbound = 1 << 1;
    private const byte Loopback = 1 << 2;
    private const byte Impostor = 1 << 3;
    private const byte IPv6 = 1 << 4;
    private const byte DirectionAndType = Sniffed | Outbound | Loopback | Impostor | IPv6;

    internal WinDivertAddress(byte[] buffer)
    {
        if (buffer.Length != Size)
            throw new ArgumentException("Invalid WINDIVERT_ADDRESS size.", nameof(buffer));
        Buffer = buffer;
    }

    internal byte[] Buffer
    {
        get;
    }
    internal long Timestamp => BinaryPrimitives.ReadInt64LittleEndian(Buffer);
    internal DivertEvent Event => (DivertEvent)Buffer[EventOffset];
    private byte Flags => Buffer[FlagsOffset];
    internal bool IsIPv6 => (Flags & IPv6) != 0;
    internal bool IsLoopback => (Flags & Loopback) != 0;
    internal bool IsOutboundCapture => (Flags & (Outbound | Sniffed)) == Outbound;
    internal bool IsDnsQuery => (Flags & DirectionAndType) == Outbound;
    internal bool IsDnsReply => (Flags & DirectionAndType) == 0;

    // SOCKET / FLOW addresses use host order. IPv4 occupies the first word of each address.
    internal ulong EndpointId => BinaryPrimitives.ReadUInt64LittleEndian(Buffer.AsSpan(Union));
    internal int ProcessId => BinaryPrimitives.ReadInt32LittleEndian(Buffer.AsSpan(ProcessOffset));
    internal uint LocalIPv4 => BinaryPrimitives.ReadUInt32LittleEndian(Buffer.AsSpan(LocalAddress));
    internal uint RemoteIPv4 => BinaryPrimitives.ReadUInt32LittleEndian(Buffer.AsSpan(RemoteAddress));
    internal ushort LocalPort => BinaryPrimitives.ReadUInt16LittleEndian(Buffer.AsSpan(SourcePort));
    internal ushort RemotePort => BinaryPrimitives.ReadUInt16LittleEndian(Buffer.AsSpan(DestinationPort));

    // NETWORK route keeps both the interface and subinterface. Preserve checksum bits on TCP replies.
    internal ulong NetworkRoute => BinaryPrimitives.ReadUInt64LittleEndian(Buffer.AsSpan(Union));

    internal void RestoreInboundRoute(ulong route)
    {
        Buffer[FlagsOffset] = (byte)(Flags & ~(Outbound | Loopback));
        BinaryPrimitives.WriteUInt64LittleEndian(Buffer.AsSpan(Union), route);
    }

    internal WinDivertAddress CreateDnsReply()
    {
        var reply = new byte[Size];
        BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(Union), NetworkRoute);
        return new WinDivertAddress(reply);
    }
}
