using System;
using System.Buffers.Binary;
using System.Diagnostics;
using Agash.StreamTransport.WebRtc;
using Agash.StreamTransport.WebRtc.CongestionControl;

namespace Unison.Studio.Desktop;

// One H.264 stream per peer. The Host stamps a frame just before encoding.
// Its 90 kHz clock gives us changes in transit time without clock sync.
internal sealed class DesktopPacketFeedback
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly PacketResult[] batch = new PacketResult[256];
    private readonly ScreamCongestionController controller = new(new ScreamOptions
    {
        MinBitrateBps = 250000, MaxBitrateBps = 4000000, StartBitrateBps = 1500000,
        QueueDelayTargetMs = 70
    });
    private readonly DesktopRate guard = new();
    private int count;
    private ushort newest;
    private ulong seen;
    private uint stamp;
    private long mediaTicks, floor, last, floorUpdated;
    private long latestDelay;
    internal long ReceivedPackets { get; private set; }
    internal long LostPackets { get; private set; }
    private int requested = 1500000;

    internal void Receive(ReadOnlySpan<byte> packet) => Receive(packet, clock.Elapsed.Ticks / 10);

    internal void Receive(ReadOnlySpan<byte> packet, long now)
    {
        // Exclude RTCP, other payloads and malformed CSRC/extension headers.
        if (packet.Length <= 12 || packet[0] >> 6 != 2 || (packet[1] & 127) != 96 ||
            BinaryPrimitives.ReadUInt32BigEndian(packet[8..]) != 1234) return;
        int header = 12 + (packet[0] & 15) * 4;
        if ((packet[0] & 16) != 0)
        {
            if (packet.Length < header + 4) return;
            header += 4 + BinaryPrimitives.ReadUInt16BigEndian(packet[(header + 2)..]) * 4;
        }
        if (packet.Length <= header) return;
        ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
        lock (batch)
        {
            if (seen == 0 || now - last > 2_000_000)
            {
                newest = unchecked((ushort)(sequence - 1));
                seen = ulong.MaxValue;
                mediaTicks = 0;
                floorUpdated = floor = now;
                stamp = timestamp;
            }
            int delta = unchecked((short)(sequence - newest));
            if (delta <= -64) return;
            if (delta <= 0)
            {
                ulong mask = 1UL << -delta;
                if ((seen & mask) != 0) return;
                seen |= mask;
            }
            else
            {
                // Leave room for reordering and NACK retransmits. Bound work on jumps.
                int steps = Math.Min(delta, 64);
                for (int i = 0; i < steps; i++)
                {
                    if ((seen & (1UL << 63)) == 0)
                    {
                        LostPackets++;
                        Add(new(unchecked((ushort)(newest + i - 63)), 0, 0, -1), now);
                    }
                    seen <<= 1;
                }
                seen |= 1;
                newest = sequence;
            }
            ReceivedPackets++;
            last = now;
            if (delta <= 0)
            {
                // Count recovered bytes without treating a retransmission's age
                // as current queue delay or moving the RTP clock backwards.
                Add(new(sequence, packet.Length + 38, now - latestDelay, now), now);
                return;
            }
            mediaTicks += unchecked((int)(timestamp - stamp));
            stamp = timestamp;
            long transit = now - mediaTicks * 100 / 9;
            // Let the minimum follow slow clock drift (up to 200 ppm).
            long drift = (now - floorUpdated) / 5000;
            floorUpdated += drift * 5000;
            floor = Math.Min(floor + drift, transit);
            // SCReAM expects RTT. Use a nominal base plus measured excess delay.
            latestDelay = 40000 + Math.Min(1_000_000, transit - floor);
            Add(new(sequence, packet.Length + 38, now - latestDelay, now), now);
        }
    }

    private void Add(PacketResult packet, long now)
    {
        batch[count++] = packet;
        if (count == batch.Length) Flush(now);
    }

    private void Flush(long now)
    {
        var samples = batch.AsSpan(0, count);
        var estimate = controller.OnFeedback(samples, now);
        long queueUs = Math.Max(0, estimate.SmoothedRttMicros - estimate.BaseRttMicros);
        requested = guard.Update(now, samples, estimate.TargetBitrateBps, queueUs);
        count = 0;
    }

    internal int ReadRate() => ReadRate(out _);

    internal int ReadRate(out long packets)
    {
        lock (batch)
        {
            packets = ReceivedPackets;
            if (count > 0) Flush(last);
            return requested;
        }
    }
}
