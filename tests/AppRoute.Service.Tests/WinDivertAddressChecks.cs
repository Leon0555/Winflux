#if WINFLUX_ATTRIBUTED
using AppRoute.Service;

internal static class WinDivertAddressChecks
{
    internal static void Run()
    {
        // Fixed WinDivert 2.2.2 x64 sample. The expected bytes must not come from the decoder.
        var raw = Convert.FromHexString(
            "08070605040302010304020000000000" +
            "18171615141312112827262524232221" +
            "78563412010200C0FFFF000000000000" +
            "00000000026433C6FFFF000000000000" +
            "0000000053D7BB010600000000000000");
        var address = new WinDivertAddress(raw);
        Require(WinDivertAddress.Size == 80 && address.Timestamp == 0x0102030405060708, "header");
        Require(address.Event == DivertEvent.SocketConnect && address.EndpointId == 0x1112131415161718UL &&
            address.ProcessId == 0x12345678, "socket identity");
        Require(address.LocalIPv4 == 0xc0000201 && address.RemoteIPv4 == 0xc6336402 &&
            address.LocalPort == 55123 && address.RemotePort == 443, "socket addresses and ports");
        Require((int)DivertLayer.Network == 0 && (int)DivertLayer.Flow == 2 && (int)DivertLayer.Socket == 3 &&
            (ulong)DivertOpenFlags.ObserveOnly == 5 && (ulong)DivertOpenFlags.NoInstall == 16, "open flags");

        foreach (var (value, kind) in new[] { (1, DivertEvent.FlowEstablished), (2, DivertEvent.FlowDeleted),
            (4, DivertEvent.SocketConnect), (7, DivertEvent.SocketClose) })
        {
            raw[9] = (byte)value;
            Require(address.Event == kind, "event reused on next receive");
        }

        // Independent expectations from the original mask operations, including checksum bits.
        for (int flags = 0; flags < 256; flags++)
        {
            var buffer = (byte[])raw.Clone();
            buffer[10] = (byte)flags;
            var frame = new WinDivertAddress(buffer);
            Require(frame.IsIPv6 == ((flags & 16) != 0) && frame.IsLoopback == ((flags & 4) != 0), "family and loopback");
            Require(frame.IsOutboundCapture == ((flags & 3) == 2), "TCP direction");
            Require(frame.IsDnsQuery == ((flags & 31) == 2) && frame.IsDnsReply == ((flags & 31) == 0), "DNS direction");
            var before = (byte[])buffer.Clone();
            var reply = frame.CreateDnsReply();
            var expected = new byte[80];
            Array.Copy(before, 16, expected, 16, 8);
            Require(reply.Buffer.SequenceEqual(expected) && before.SequenceEqual(buffer), "new DNS reply, original intact");

            frame.RestoreInboundRoute(0x8877665544332211UL);
            before[10] &= 0xf9;
            Convert.FromHexString("1122334455667788").CopyTo(before, 16);
            Require(buffer.SequenceEqual(before) && frame.NetworkRoute == 0x8877665544332211UL, "TCP return route");
        }

        foreach (int length in new[] { 0, 79, 81 })
        {
            try
            {
                _ = new WinDivertAddress(new byte[length]);
                throw new InvalidOperationException("Unexpected buffer size accepted");
            }
            catch (ArgumentException) { }
        }
        Console.WriteLine("PASS WinDivert 2.2.2 address, 256 flag combinations, TCP and DNS return metadata");
    }

    private static void Require(bool result, string label)
    {
        if (!result)
            throw new InvalidDataException(label);
    }
}
#endif