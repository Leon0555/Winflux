using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AppRoute.Service;

// Only this adapter issues the actual Windows socket control calls. Tests can replace it;
// substitute metadata is never evidence of a redirected Windows connection.
public interface IRedirectSocketIo
{
    int Query(Socket accepted, int code, byte[] output);
    int Set(Socket outbound, int code, byte[] input);
}

public sealed class WindowsRedirectSocketIo : IRedirectSocketIo
{
    public int Query(Socket accepted, int code, byte[] output) => accepted.IOControl(code, null, output);
    public int Set(Socket outbound, int code, byte[] input) => outbound.IOControl(code, input, null);
}

public sealed class WfpRedirectRecords
{
    public const int MaximumBytes = 65536;
    private readonly byte[] bytes;
    internal WfpRedirectRecords(ReadOnlySpan<byte> value)
    {
        if (value.Length is 0 or > MaximumBytes)
            throw new InvalidDataException("Missing or oversized WFP redirect records.");
        bytes = value.ToArray();
    }
    internal byte[] Copy() => bytes.ToArray();
}

public sealed record RedirectedDestination(ulong Revision, uint AttributionProcessId, IPEndPoint Destination);
public sealed record WfpRedirectMetadata(RedirectedDestination Context, WfpRedirectRecords Records)
{
    // _WSAIOW(IOC_VENDOR, 220/221/222), not ordinary device IOCTL codes.
    public const int QueryRecords = unchecked((int)0x980000DC);
    public const int QueryContext = unchecked((int)0x980000DD);
    public const int SetRecords = unchecked((int)0x980000DE);
    public const int ContextBytes = 48;

    public static WfpRedirectMetadata Read(Socket accepted, ulong currentRevision, IRedirectSocketIo io)
    {
        if (accepted.SocketType != SocketType.Stream || accepted.ProtocolType != ProtocolType.Tcp ||
            accepted.AddressFamily != AddressFamily.InterNetwork || !accepted.Connected ||
            accepted.LocalEndPoint is not IPEndPoint local || !IPAddress.IsLoopback(local.Address))
            throw new InvalidDataException("Expected an accepted IPv4 TCP loopback socket.");
        byte[] context = new byte[ContextBytes];
        int count = io.Query(accepted, QueryContext, context);
        if (count != ContextBytes)
            throw new InvalidDataException("Invalid WFP redirect context size.");
        var destination = ParseContext(context, currentRevision);
        byte[] records = new byte[WfpRedirectRecords.MaximumBytes];
        count = io.Query(accepted, QueryRecords, records);
        if (count is <= 0 or > WfpRedirectRecords.MaximumBytes)
            throw new InvalidDataException("Invalid WFP redirect records size.");
        return new(destination, new WfpRedirectRecords(records.AsSpan(0, count)));
    }

    public static RedirectedDestination ParseContext(ReadOnlySpan<byte> bytes, ulong currentRevision)
    {
        if (bytes.Length != ContextBytes || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x31525241 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]) != 1 || BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]) != ContextBytes)
            throw new InvalidDataException("Invalid redirect context envelope.");
        ulong revision = BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
        ulong pid = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
        if (currentRevision == 0 || revision != currentRevision || pid is 0 or > uint.MaxValue)
            throw new InvalidDataException("Stale revision or invalid attribution in redirect context.");
        // The experimental relay intentionally supports IPv4 only. No mapped/IPv6 guesses.
        if (BinaryPrimitives.ReadUInt16LittleEndian(bytes[24..]) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[28..]) != 0 || !bytes[36..48].SequenceEqual(new byte[12]))
            throw new InvalidDataException("Unsupported address family or invalid IPv4 context padding.");
        int port = BinaryPrimitives.ReadUInt16BigEndian(bytes[26..]);
        var address = new IPAddress(bytes[32..36]);
        if (port == 0 || bytes[32] == 0 || bytes[32] >= 224 || IPAddress.IsLoopback(address))
            throw new InvalidDataException("Invalid or exempt redirect destination.");
        return new(revision, (uint)pid, new IPEndPoint(address, port));
    }
}
