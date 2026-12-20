using System.Buffers.Binary;

namespace AppRoute.Service;

// Standard, single-question DNS. Only a bounded OPT record can follow the question.
// Answers remain wire data. No domain, response bytes or IPs are logged.
internal sealed record DnsMessage(byte[] Wire, int End, int Capacity, ushort Type)
{
    internal static ushort Word(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);

    private static int Name(ReadOnlySpan<byte> data, int start, bool compressed)
    {
        int p = start;
        while (p < data.Length && p - start < 255)
        {
            int size = data[p++];
            if (size == 0)
                return p;
            if (size <= 63)
            {
                p += size;
                continue;
            }
            if (compressed && size >= 192 && p < data.Length)
            {
                int pointer = ((size & 63) << 8) + data[p];
                if (pointer >= 12 && pointer < start)
                    return p + 1;
            }
            return -1;
        }
        return -1;
    }

    internal static DnsMessage? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 17 or > 4096 || (Word(data, 2) & ~0x0130) != 0 ||
            Word(data, 4) != 1 || Word(data, 6) != 0 || Word(data, 8) != 0 || Word(data, 10) > 1)
            return null;
        int tail = Name(data, 12, false);
        if (tail < 13 || tail + 4 > data.Length || Word(data, tail + 2) != 1)
            return null;
        ushort type = Word(data, tail);
        if (type is not (1 or 28 or 65))
            return null;
        int end = tail + 4, capacity = 512;
        if (Word(data, 10) == 0)
        {
            if (end != data.Length)
                return null;
        }
        else
        {
            if (end + 11 > data.Length || data[end] != 0 || Word(data, end + 1) != 41 ||
                Word(data, end + 5) != 0 || end + 11 + Word(data, end + 9) != data.Length)
                return null;
            capacity = Math.Clamp((int)Word(data, end + 3), 512, 1232);
            for (int p = end + 11; p < data.Length;)
            {
                if (p + 4 > data.Length)
                    return null;
                p += 4 + Word(data, p + 2);
                if (p > data.Length)
                    return null;
            }
        }
        return new(data.ToArray(), end, capacity, type);
    }

    internal byte[] Failed()
    {
        byte[] result = Wire[..End];
        result[2] |= 128;
        result[3] = (byte)((result[3] & 0x10) | 0x82);
        result[10] = result[11] = 0;
        return result;
    }

    internal bool Matches(ReadOnlySpan<byte> answer)
    {
        if (answer.Length < End || answer.Length > Capacity ||
            Word(answer, 0) != Word(Wire, 0) || (answer[2] & 0xfa) != 0x80 || (answer[3] & 64) != 0 ||
            Word(answer, 4) != 1 || !answer[12..End].SequenceEqual(Wire.AsSpan(12, End - 12)))
            return false;
        int offset = End, count = Word(answer, 6) + Word(answer, 8) + Word(answer, 10);
        for (int i = 0; i < count; i++)
        {
            offset = Name(answer, offset, true);
            if (offset < 0 || offset + 10 > answer.Length)
                return false;
            int length = Word(answer, offset + 8);
            if (Word(answer, offset) switch
            {
                1 => length != 4,
                28 => length != 16,
                _ => false
            })
                return false;
            offset += 10 + length;
            if (offset > answer.Length)
                return false;
        }
        return offset == answer.Length;
    }
}
