using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Unison.Machine;

// One low-delay AVC access unit per fragment. DTS = PTS. Patch the last duration
// when the next change arrives, so a stationary window needs no duplicate frames.
internal sealed class FragmentedMp4(Stream file, int width, int height, int fps)
{
    private const int Scale = 1000000;
    private readonly List<(int Offset, int Count)> _units = new(8);
    private uint number;
    private long previous,
        durationOffset;

    private readonly byte[] word = new byte[4];
    private readonly byte[] fragment = new byte[112];

    private void Write(byte[] data) => file.Write(data, 0, data.Length);

    private void U(long value)
    {
        BinaryPrimitives.WriteUInt32BigEndian(word, checked((uint)value));
        Write(word);
    }

    private void Long(long value)
    {
        U(value >> 32);
        U(value & uint.MaxValue);
    }

    private void Short(int value)
    {
        file.WriteByte((byte)(value >> 8));
        file.WriteByte((byte)value);
    }

    private void Text(string value) => Write(Encoding.ASCII.GetBytes(value));

    private void Zero(int bytes) => Write(new byte[bytes]);

    private void Box(string name, Action body)
    {
        long start = file.Position;
        U(0);
        Text(name);
        body();
        long end = file.Position;
        file.Position = start;
        U(end - start);
        file.Position = end;
    }

    private void Matrix()
    {
        U(65536);
        Zero(12);
        U(65536);
        Zero(12);
        U(0x40000000);
    }

    private void Header(byte[] sps, byte[] pps, long utc)
    {
        Box(
            "ftyp",
            () =>
            {
                Text("iso6");
                U(1);
                Text("iso6isomavc1mp41");
            }
        );
        // Private timing metadata in a skippable box. Replay can index without an OS decoder.
        Box(
            "free",
            () =>
            {
                Text("UNI1");
                Long(utc);
                U(width);
                U(height);
                U(sps.Length);
                Write(sps);
                U(pps.Length);
                Write(pps);
            }
        );
        Box(
            "moov",
            () =>
            {
                Box(
                    "mvhd",
                    () =>
                    {
                        Zero(12);
                        U(Scale);
                        U(0);
                        U(65536);
                        Short(256);
                        Zero(10);
                        Matrix();
                        Zero(24);
                        U(2);
                    }
                );
                Box(
                    "trak",
                    () =>
                    {
                        Box(
                            "tkhd",
                            () =>
                            {
                                U(7);
                                Zero(8);
                                U(1);
                                Zero(24);
                                Matrix();
                                U(width << 16);
                                U(height << 16);
                            }
                        );
                        Box(
                            "mdia",
                            () =>
                            {
                                Box(
                                    "mdhd",
                                    () =>
                                    {
                                        Zero(12);
                                        U(Scale);
                                        U(0);
                                        U(0x55c40000);
                                    }
                                );
                                Box(
                                    "hdlr",
                                    () =>
                                    {
                                        Zero(8);
                                        Text("vide");
                                        Zero(13);
                                    }
                                );
                                Box(
                                    "minf",
                                    () =>
                                    {
                                        Box(
                                            "vmhd",
                                            () =>
                                            {
                                                U(1);
                                                Zero(8);
                                            }
                                        );
                                        Box(
                                            "dinf",
                                            () =>
                                                Box(
                                                    "dref",
                                                    () =>
                                                    {
                                                        U(0);
                                                        U(1);
                                                        Box("url ", () => U(1));
                                                    }
                                                )
                                        );
                                        Box(
                                            "stbl",
                                            () =>
                                            {
                                                Box(
                                                    "stsd",
                                                    () =>
                                                    {
                                                        U(0);
                                                        U(1);
                                                        Box(
                                                            "avc1",
                                                            () =>
                                                            {
                                                                Zero(6);
                                                                Short(1);
                                                                Zero(16);
                                                                Short(width);
                                                                Short(height);
                                                                U(72 << 16);
                                                                U(72 << 16);
                                                                U(0);
                                                                Short(1);
                                                                Zero(32);
                                                                Short(24);
                                                                Short(65535);
                                                                Box(
                                                                    "avcC",
                                                                    () =>
                                                                    {
                                                                        file.WriteByte(1);
                                                                        file.Write(sps, 1, 3);
                                                                        Short(0xffe1);
                                                                        Short(sps.Length);
                                                                        Write(sps);
                                                                        file.WriteByte(1);
                                                                        Short(pps.Length);
                                                                        Write(pps);
                                                                    }
                                                                );
                                                            }
                                                        );
                                                    }
                                                );
                                                foreach (string type in new[] { "stts", "stsc", "stsz", "stco" })
                                                    Box(type, () => Zero(type == "stsz" ? 12 : 8));
                                            }
                                        );
                                    }
                                );
                            }
                        );
                    }
                );
                Box(
                    "mvex",
                    () =>
                        Box(
                            "trex",
                            () =>
                            {
                                U(0);
                                U(1);
                                U(1);
                                Zero(12);
                            }
                        )
                );
            }
        );
    }

    private static ReadOnlySpan<byte> StartCode => [0, 0, 1];

    internal static bool IsKey(byte[] data)
    {
        ReadOnlySpan<byte> span = data;
        int start = -1;
        int pos = 0;
        while (pos < span.Length)
        {
            int rel = span[pos..].IndexOf(StartCode);
            if (rel < 0)
                break;
            int sc = pos + rel;
            int end = sc > 0 && span[sc - 1] == 0 ? sc - 1 : sc;
            if (start >= 0 && end > start && (span[start] & 31) == 5)
                return true;
            start = sc + 3;
            pos = start;
        }
        return start >= 0 && start < span.Length && (span[start] & 31) == 5;
    }

    public bool Append(byte[] annexB, long ticks, long utc)
    {
        byte[]? sps = null,
            pps = null;
        bool key = false;
        int length = 0;
        _units.Clear();
        ReadOnlySpan<byte> span = annexB;
        int start = -1;
        int pos = 0;
        void Accept(int offset, int count)
        {
            int type = annexB[offset] & 31;
            if (type == 7)
                sps = annexB.AsSpan(offset, count).ToArray();
            else if (type == 8)
                pps = annexB.AsSpan(offset, count).ToArray();
            else
            {
                key |= type == 5;
                length += 4 + count;
                _units.Add((offset, count));
            }
        }
        while (pos < span.Length)
        {
            int rel = span[pos..].IndexOf(StartCode);
            if (rel < 0)
                break;
            int sc = pos + rel;
            int end = sc > 0 && span[sc - 1] == 0 ? sc - 1 : sc;
            if (start >= 0 && end > start)
                Accept(start, end - start);
            start = sc + 3;
            pos = start;
        }
        if (start >= 0 && start < span.Length)
            Accept(start, span.Length - start);
        if (number == 0)
        {
            if (!key || sps is not { Length: >= 4 and <= 65535 } || pps is not { Length: > 0 and <= 65535 })
                throw new InvalidDataException("H.264 encoder did not supply an initial IDR with parameter sets.");
            Header(sps, pps, utc);
        }
        if (length == 0)
            throw new InvalidDataException("Empty H.264 sample.");
        Extend(ticks);
        previous = ticks / 10;
        // 104-byte moof plus 8-byte mdat header. Write sequentially once the header is complete.
        durationOffset = file.Position + 92;
        Span<byte> moof = fragment;
        BinaryPrimitives.WriteUInt32BigEndian(moof[0..], 104);
        BinaryPrimitives.WriteUInt32BigEndian(moof[4..], 0x6d6f6f66); // moof
        BinaryPrimitives.WriteUInt32BigEndian(moof[8..], 16);
        BinaryPrimitives.WriteUInt32BigEndian(moof[12..], 0x6d666864); // mfhd
        BinaryPrimitives.WriteUInt32BigEndian(moof[16..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(moof[20..], ++number);
        BinaryPrimitives.WriteUInt32BigEndian(moof[24..], 80);
        BinaryPrimitives.WriteUInt32BigEndian(moof[28..], 0x74726166); // traf
        BinaryPrimitives.WriteUInt32BigEndian(moof[32..], 20);
        BinaryPrimitives.WriteUInt32BigEndian(moof[36..], 0x74666864); // tfhd
        BinaryPrimitives.WriteUInt32BigEndian(moof[40..], 0x020002);
        BinaryPrimitives.WriteUInt32BigEndian(moof[44..], 1);
        BinaryPrimitives.WriteUInt32BigEndian(moof[48..], 1);
        BinaryPrimitives.WriteUInt32BigEndian(moof[52..], 20);
        BinaryPrimitives.WriteUInt32BigEndian(moof[56..], 0x74666474); // tfdt
        BinaryPrimitives.WriteUInt32BigEndian(moof[60..], 0x01000000);
        BinaryPrimitives.WriteInt64BigEndian(moof[64..], previous);
        BinaryPrimitives.WriteUInt32BigEndian(moof[72..], 32);
        BinaryPrimitives.WriteUInt32BigEndian(moof[76..], 0x7472756e); // trun
        BinaryPrimitives.WriteUInt32BigEndian(moof[80..], 0x701);
        BinaryPrimitives.WriteUInt32BigEndian(moof[84..], 1);
        BinaryPrimitives.WriteUInt32BigEndian(moof[88..], 112);
        BinaryPrimitives.WriteUInt32BigEndian(moof[92..], (uint)(Scale / fps));
        BinaryPrimitives.WriteUInt32BigEndian(moof[96..], checked((uint)length));
        BinaryPrimitives.WriteUInt32BigEndian(moof[100..], key ? 0x02000000u : 0x01010000u);
        BinaryPrimitives.WriteUInt32BigEndian(moof[104..], checked((uint)(length + 8)));
        BinaryPrimitives.WriteUInt32BigEndian(moof[108..], 0x6d646174); // mdat
        Write(fragment);
        foreach (var (offset, count) in _units)
        {
            BinaryPrimitives.WriteUInt32BigEndian(word, checked((uint)count));
            Write(word);
            file.Write(annexB, offset, count);
        }
        file.Flush();
        return key;
    }

    public void Extend(long ticks)
    {
        if (number == 0)
            return;
        long end = file.Position;
        file.Position = durationOffset;
        U(Math.Min(uint.MaxValue, Math.Max(1, ticks / 10 - previous)));
        file.Position = end;
    }
}
