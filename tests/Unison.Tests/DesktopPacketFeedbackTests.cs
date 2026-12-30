using System.Buffers.Binary;
using System.IO;
using System.Threading.Tasks;
using Unison.Host;
using Unison.Studio.Desktop;
using Xunit;

namespace Unison.Tests;

public sealed class DesktopPacketFeedbackTests
{
    private static byte[] Packet(int sequence, uint stamp = 0)
    {
        var data = new byte[1100];
        data[0] = 128;
        data[1] = 96 | 128;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), (ushort)sequence);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), stamp);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), 1234);
        return data;
    }

    [Fact]
    public async Task Native_interceptor_preserves_fragmented_H264_and_REMB()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            !File.Exists(Path.Combine(AppContext.BaseDirectory, "datachannel.dll"))) return;

        using var sender = new VideoPeer(loopback: true);
        using var viewer = new VideoPeer(loopback: true);
        var feedback = new DesktopPacketFeedback();
        var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.ObservePackets(feedback.Receive);
        viewer.Received = (data, _) => received.TrySetResult(data.Length);
        sender.Connect(viewer.Answer(sender.Offer(desktop: true)));
        for (int i = 0; i < 200 && (!sender.Open || !viewer.Open); i++) await Task.Delay(25);
        Assert.True(sender.Open && viewer.Open);
        byte[] frame = new byte[3500];
        frame[3] = 1;
        frame[4] = 0x65;
        frame.AsSpan(5).Fill(42);
        for (uint i = 1; i <= 20 && !received.Task.IsCompleted; i++)
        {
            sender.Send(frame, frame.Length, i * 3000);
            await Task.Delay(25);
        }
        Assert.True(await received.Task.WaitAsync(TimeSpan.FromSeconds(2)) >= frame.Length - 1);
        Assert.True(feedback.ReceivedPackets >= 4);
        for (int i = 0; i < 20 && sender.Bitrate != 500000; i++)
        {
            viewer.RequestBitrate(500000);
            await Task.Delay(25);
        }
        Assert.Equal(500000, sender.Bitrate);
    }

    [Fact]
    public void Ignores_control_foreign_and_truncated_packets()
    {
        var feedback = new DesktopPacketFeedback();
        var data = Packet(0);
        feedback.Receive(data.AsSpan(0, 12), 0);
        data[1] = 200;
        feedback.Receive(data, 10);
        data[1] = 96;
        data[0] |= 16;
        feedback.Receive(data.AsSpan(0, 15), 20);
        data[15] = 64;
        feedback.Receive(data.AsSpan(0, 17), 30);
        data[8] = 1;
        feedback.Receive(data, 40);
        Assert.Equal(0, feedback.ReceivedPackets);
        Assert.Equal(1500000, feedback.ReadRate());
    }

    [Fact]
    public void Sequence_wrap_reordering_and_retransmission_count_once()
    {
        var feedback = new DesktopPacketFeedback();
        feedback.Receive(Packet(65534, uint.MaxValue - 2999), 0);
        feedback.Receive(Packet(0), 33333);
        feedback.Receive(Packet(65535, uint.MaxValue - 2999), 33334);
        feedback.Receive(Packet(65535, uint.MaxValue - 2999), 33335);
        for (int i = 1; i <= 80; i++)
            feedback.Receive(Packet(i, (uint)i * 90), 33335 + i * 1000);
        Assert.Equal(83, feedback.ReceivedPackets);
        Assert.Equal(0, feedback.LostPackets);
        Assert.True(feedback.ReadRate() >= 1500000);
    }

    [Fact]
    public void Delayed_retransmissions_do_not_create_a_phantom_queue()
    {
        var feedback = new DesktopPacketFeedback();
        for (int i = 0; i < 120; i++)
        {
            feedback.Receive(Packet(2 * i, (uint)i * 900), i * 10000);
            if (i >= 20)
                feedback.Receive(Packet(2 * (i - 20) + 1, (uint)(i - 20) * 900), i * 10000 + 1);
            feedback.ReadRate();
        }
        Assert.Equal(0, feedback.LostPackets);
        Assert.Equal(220, feedback.ReceivedPackets);
        Assert.True(feedback.ReadRate() >= 1350000);
    }

    [Fact]
    public void Counts_a_gap_only_after_the_reorder_window_and_reanchors_after_idle()
    {
        var feedback = new DesktopPacketFeedback();
        feedback.Receive(Packet(0), 0);
        for (int i = 2; i <= 64; i++) feedback.Receive(Packet(i), i);
        Assert.Equal(0, feedback.LostPackets);
        feedback.Receive(Packet(65), 65);
        Assert.Equal(1, feedback.LostPackets);
        feedback.Receive(Packet(1), 66);
        Assert.Equal(65, feedback.ReceivedPackets);
        feedback.ReadRate();
        feedback.Receive(Packet(42000), 5000000);
        Assert.Equal(66, feedback.ReceivedPackets);
        Assert.Equal(1, feedback.LostPackets);
    }

    [Fact]
    public void Slow_probes_allow_the_host_to_finish_its_low_bandwidth_hold()
    {
        var rate = new DesktopRate();
        var sizing = new Unison.Machine.DesktopResolution();
        for (int ms = 0; ms < 3000; ms += 50) sizing.Observe(1500000, ms);
        rate.Update(0, [], 250000, 90000);
        int peak = 0;
        for (int ms = 0; ms < 5000; ms += 50)
        {
            int target = rate.Update(ms * 1000L, [], 1500000, 10000);
            peak = Math.Max(peak, target);
            sizing.Observe(target, 3000 + ms);
        }
        Assert.InRange(peak, 600000, 699999);
        Assert.Equal(50, sizing.Percent);
    }

    [Fact]
    public void Confirmed_delivery_survives_a_short_cut_but_yields_to_sustained_congestion()
    {
        var rate = new DesktopRate();
        int Sample(long ms, int bytes, long queue, int estimate)
        {
            long now = ms * 1000;
            var packet = new Agash.StreamTransport.WebRtc.PacketResult(1, bytes, now - 40000 - queue, now);
            return rate.Update(now, [packet], estimate, queue);
        }

        rate.Update(0, [], 250000, 90000);
        for (int t = 50; t <= 150; t += 50) Sample(t, 3000, 0, 300000);
        Assert.True(Sample(200, 9000, 0, 300000) >= 1350000);
        // A brief queue spike must still lower the sending rate immediately.
        Assert.True(Sample(250, 2000, 100000, 300000) < 700000);
        Assert.True(Sample(300, 2000, 0, 300000) >= 1350000);
        for (int t = 350; t <= 650; t += 50) Sample(t, 2000, 100000, 300000);
        Assert.True(Sample(700, 2000, 0, 300000) < 700000);
    }

    [Fact]
    public void A_delivery_burst_cannot_end_a_probe_while_delay_is_elevated()
    {
        var guard = new DesktopRate();
        guard.Update(0, [], 250000, 90000);
        for (long time = 100000; time <= 300000; time += 100000)
        {
            var sample = new Agash.StreamTransport.WebRtc.PacketResult(1, 9000, time - 100000, time);
            Assert.True(guard.Update(time, [sample], 2000000, 60000) <= 680000);
        }
        var clear = new Agash.StreamTransport.WebRtc.PacketResult(2, 9000, 360000, 400000);
        Assert.True(guard.Update(400000, [clear], 2000000, 10000) >= 1350000);
    }

    [Fact]
    public void Growing_queue_cuts_rate_without_a_decoded_frame_and_recovers()
    {
        var feedback = new DesktopPacketFeedback();
        for (int i = 0; i < 50; i++)
        {
            feedback.Receive(Packet(i, (uint)i * 900), i * 30000);
            Assert.InRange(feedback.ReadRate(), 250000, 4000000);
        }
        Assert.True(feedback.ReadRate() <= 600000);
        for (int i = 50; i < 450; i++)
        {
            feedback.Receive(Packet(i, (uint)i * 900 + 90000), i * 10000 + 1000000);
            feedback.ReadRate();
        }
        Assert.True(feedback.ReadRate() >= 1350000);
    }

    [Fact]
    public void Medium_bottleneck_avoids_slow_trap_and_demotes_when_capacity_actually_drops()
    {
        var guard = new DesktopRate();
        long now = 0;
        // Establish 40 ms base RTT and ~1500 kbps delivery (~4700 B per 25 ms).
        for (int i = 0; i < 12; i++, now += 25_000)
        {
            var p = new Agash.StreamTransport.WebRtc.PacketResult((ushort)i, 4700, now - 40_000, now);
            guard.Update(now, [p], 1_500_000, 10_000);
        }
        // Keyframe burst spikes queue and causes SCReAM to overreact below 500 kbps while link still delivers ~1500 kbps.
        int rate = 0;
        for (int i = 12; i < 20; i++, now += 25_000)
        {
            var p = new Agash.StreamTransport.WebRtc.PacketResult((ushort)i, 4700, now - 135_000, now);
            rate = guard.Update(now, [p], 350_000, 80_000);
        }
        Assert.InRange(rate, 750_000, 1_300_000);

        // After queue drains, medium ceiling holds cleanly below the 1350 kbps 720p oscillation threshold.
        for (int i = 20; i < 28; i++, now += 25_000)
        {
            var p = new Agash.StreamTransport.WebRtc.PacketResult((ushort)i, 3300, now - 50_000, now);
            rate = guard.Update(now, [p], 350_000, 20_000);
        }
        Assert.InRange(rate, 820_000, 1_300_000);

        // If the link genuinely drops to ~450 kbps (~1400 B per 25 ms) with sustained queue, demote immediately.
        for (int i = 28; i < 40; i++, now += 25_000)
        {
            var p = new Agash.StreamTransport.WebRtc.PacketResult((ushort)i, 1400, now - 140_000, now);
            rate = guard.Update(now, [p], 300_000, 90_000);
        }
        Assert.Equal(250_000, rate);
    }

    [Fact]
    public void Idle_pause_does_not_misclassify_an_unconstrained_link_as_slow()
    {
        var guard = new DesktopRate();
        long now = 0;
        for (int i = 0; i < 12; i++, now += 25_000)
        {
            var p = new Agash.StreamTransport.WebRtc.PacketResult((ushort)i, 6000, now - 40_000, now);
            guard.Update(now, [p], 2_000_000, 5_000);
        }
        // Jump 3 seconds (static desktop) and deliver one bursty frame.
        now += 3_000_000;
        var resume = new Agash.StreamTransport.WebRtc.PacketResult(100, 6000, now - 120_000, now);
        int rate = guard.Update(now, [resume], 1_600_000, 70_000);
        Assert.True(rate >= 1_500_000, $"Expected unconstrained rate after idle pause, got {rate}.");
    }

    [Fact]
    public void High_capacity_link_transient_cut_does_not_trap_in_slow_mode()
    {
        var guard = new DesktopRate();
        long now = 0;
        // Deliver ~3 Mbps (~9400 B per 25 ms) on an unshaped link.
        for (int i = 0; i < 16; i++, now += 25_000)
        {
            var p = new Agash.StreamTransport.WebRtc.PacketResult((ushort)i, 9400, now - 40_000, now);
            guard.Update(now, [p], 3_000_000, 10_000);
        }
        // A transient jitter/keyframe spike briefly pushes SCReAM's estimate below 500 kbps.
        var spike = new Agash.StreamTransport.WebRtc.PacketResult(20, 9400, now - 110_000, now);
        guard.Update(now, [spike], 400_000, 75_000);
        now += 25_000;
        // Once SCReAM recovers, the guard must immediately restore full bitrate instead of entering 250/730 kbps slow mode.
        var clear = new Agash.StreamTransport.WebRtc.PacketResult(21, 9400, now - 40_000, now);
        int rate = guard.Update(now, [clear], 2_500_000, 15_000);
        Assert.True(rate >= 1_500_000, $"Expected immediate recovery on high-capacity link, got {rate}.");
    }
}
