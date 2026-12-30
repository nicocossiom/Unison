using System;
using System.Collections.Generic;
using System.IO;

namespace Unison.Studio;

// Access units from the Server use Annex B, including parameter sets on random access.
internal static class Avc
{
    internal static IEnumerable<ArraySegment<byte>> Units(byte[] bytes)
    {
        int start = -1;
        for (int i = 2; i < bytes.Length; i++)
        {
            if (bytes[i] != 1 || bytes[i - 1] != 0 || bytes[i - 2] != 0) continue;
            int end = i - 2;
            while (end > start && end > 0 && bytes[end - 1] == 0) end--;
            if (start >= 0 && end > start) yield return new(bytes, start, end - start);
            start = i + 1;
        }
        if (start < 0 || start >= bytes.Length) throw new InvalidDataException("Missing H.264 NAL unit.");
        yield return new(bytes, start, bytes.Length - start);
    }

    // Android needs visible dimensions before Configure. Accept progressive 8-bit 4:2:0.
    internal static (int Width, int Height) Dimensions(ReadOnlySpan<byte> sps)
    {
        if (sps.Length < 5 || sps.Length > 65536 || (sps[0] & 31) != 7) throw Invalid();
        var raw = new byte[sps.Length];
        int n = 0;
        for (int i = 1; i < sps.Length; i++)
        {
            if (i >= 3 && sps[i] == 3 && sps[i-1] == 0 && sps[i-2] == 0) continue;
            raw[n++] = sps[i];
        }
        int bit = 24;
        int Read()
        {
            if (bit >= n * 8) throw Invalid();
            return (raw[bit / 8] >> (7 - bit++ % 8)) & 1;
        }
        int Code()
        {
            int zeros = 0, value = 1;
            while (Read() == 0) if (++zeros > 24) throw Invalid();
            while (zeros-- > 0) value = value * 2 + Read();
            return value - 1;
        }
        Code();
        if (raw[0] is 100 or 110 or 122 or 244)
        {
            if (Code() != 1 || Code() != 0 || Code() != 0) throw Invalid();
            Read();
            if (Read() != 0) throw Invalid();
        }
        else if (raw[0] is not (66 or 77 or 88)) throw Invalid();
        Code();
        switch (Code())
        {
            case 0: Code(); break;
            case 1:
                Read(); Code(); Code();
                int count = Code();
                if (count > 255) throw Invalid();
                while (count-- > 0) Code();
                break;
            case 2: break;
            default: throw Invalid();
        }
        Code(); Read();
        int w = 16 * (Code() + 1), h = 16 * (Code() + 1);
        if (Read() == 0 || w > 3840 || h > 3840) throw Invalid();
        Read();
        if (Read() != 0)
        {
            w -= 2 * (Code() + Code());
            h -= 2 * (Code() + Code());
        }
        if (w <= 0 || h <= 0 || w * h > 3840 * 2160) throw Invalid();
        return (w, h);
    }

    private static InvalidDataException Invalid() => new("Unsupported or damaged H.264 sequence parameters.");
}
