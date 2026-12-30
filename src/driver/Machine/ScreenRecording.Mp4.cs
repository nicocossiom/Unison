using System;
using System.Buffers.Binary;
using System.IO;

namespace Unison.Machine;

public sealed partial class ScreenRecording
{
    private const int BoxFree = 0x66726565; // "free"
    private const int BoxMoof = 0x6d6f6f66; // "moof"
    private const int BoxUnison1 = 0x554E4931; // "UNI1"
    private const int BoxMdat = 0x6d646174; // "mdat"

    private long _origin,
        _tail;
    private ScreenFormat? _mp4Format;
    private byte[] _parameters = [];

    private static int Int(byte[] b, int i) => BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(i, 4));

    private static long Long(byte[] b, int i) => BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(i, 8));

    // Only the Host's constrained fragmented MP4 layout is indexed here. Leave a
    // partially written fragment for the next refresh and skip complete media payloads.
    private void ScanMp4(bool refreshTail)
    {
        long end = _file.Length;
        bool grew = false;
        while (_scanned + 8 <= end)
        {
            int peek = (int)Math.Min(_scratch.Length, end - _scanned);
            ReadInto(_scanned, _scratch, 0, peek);
            int length = Int(_scratch, 0);
            if (length == 0 || _scanned + length > end)
                break;
            if (length < 8)
                throw new InvalidDataException("Invalid MP4 box.");
            int type = Int(_scratch, 4);
            if (type == BoxFree && length is >= 36 and < 140000)
            {
                byte[] data = Read(_scanned, length);
                if (Int(data, 8) == BoxUnison1)
                {
                    _origin = Long(data, 12);
                    int w = Int(data, 20),
                        h = Int(data, 24);
                    if (w is < 1 or > 3840 || h is < 1 or > 3840 || w * h > 3840 * 2160)
                        throw new InvalidDataException("Invalid MP4 canvas.");
                    _mp4Format = new ScreenFormat(0, w, h, w, h, 1);
                    byte[] parameters = data.AsSpan(28).ToArray();
                    AnnexB(parameters, 0, parameters.Length);
                    _parameters = parameters;
                }
            }
            if (type == BoxMoof)
            {
                if (length != 104 || _mp4Format == null)
                    throw new InvalidDataException("Expected a Unison fragmented MP4 recording.");
                if (peek < 112)
                    break;
                int bytes = Int(_scratch, 96);
                if (bytes is <= 0 or > 33554432 || Int(_scratch, 104) != bytes + 8 || Int(_scratch, 108) != BoxMdat)
                    throw new InvalidDataException("Invalid MP4 media fragment.");
                if (_scanned + 112 + bytes > end)
                    break;
                long ticks = checked(_origin + Long(_scratch, 64) * 10);
                bool key = (Int(_scratch, 100) & 65536) == 0;
                _marks.Add(new Mark(_scanned + 112, bytes, ticks, key));
                _tail = BinaryPrimitives.ReadUInt32BigEndian(_scratch.AsSpan(92, 4)) * 10L;
                length = 112 + bytes;
            }
            _scanned += length;
            grew = true;
        }
        // The last duration is updated in place on stop, including an idle tail.
        if (!grew && refreshTail && _marks.Count > 0)
        {
            ReadInto(_marks[_marks.Count - 1].At - 20, _scratch, 0, 4);
            _tail = BinaryPrimitives.ReadUInt32BigEndian(_scratch.AsSpan(0, 4)) * 10L;
        }
    }

    private static void AnnexB(byte[] data, int offset, int length)
    {
        int end = offset + length;
        for (int i = offset; i < end; )
        {
            if (end - i < 4)
                throw new InvalidDataException("Truncated AVC length.");
            int bytes = Int(data, i);
            if (bytes <= 0 || bytes > end - i - 4)
                throw new InvalidDataException("Invalid AVC length.");
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(i, 4), 1);
            i += 4 + bytes;
        }
    }

    private ScreenFrame ReadFrame(int index)
    {
        var mark = _marks[index];
        int prefix = mark.Key ? _parameters.Length : 0;
        byte[] data = new byte[prefix + mark.Length];
        if (prefix > 0)
            Buffer.BlockCopy(_parameters, 0, data, 0, prefix);
        ReadInto(mark.At, data, prefix, mark.Length);
        AnnexB(data, prefix, mark.Length);
        return new ScreenFrame(index + 1, mark.Ticks, data);
    }
}
