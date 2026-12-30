using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

public sealed class VideoEngineTests
{
    [Fact]
    public void Adaptive_preview_ignores_startup_and_transient_delays_then_recovers_gradually()
    {
        var quality = new Unison.Server.PreviewQuality();
        Assert.False(quality.Observe(1000, 0));
        Assert.False(quality.Observe(300, 1000));
        Assert.False(quality.Observe(300, 1300));
        Assert.False(quality.Observe(90, 1600));
        Assert.Equal(0, quality.Height);
        long now = 2000;
        foreach (int height in new[] { 720, 480 })
        {
            for (int i = 0; i < 3; i++)
                Assert.Equal(i == 2, quality.Observe(300, now += 300));
            Assert.Equal(height, quality.Height);
            Assert.False(quality.Observe(300, now += 300));
        }
        for (int i = 0; i < 40; i++)
            Assert.False(quality.Observe(40, now += 250));
        Assert.True(quality.Observe(40, now += 5000));
        Assert.Equal(720, quality.Height);
        Assert.False(quality.Observe(40, now += 250));
        for (int i = 0; i < 32; i++)
            Assert.False(quality.Observe(40, now += 250));
        Assert.True(quality.Observe(40, now += 250));
        Assert.Equal(0, quality.Height);
        quality.Disable();
        for (int i = 0; i < 10; i++) Assert.False(quality.Observe(300, now += 300));
    }

    [Fact]
    public void Preview_adapter_accepts_only_explicit_pci_ids_or_automatic_selection()
    {
        Assert.Null(Unison.Server.VideoWorker.AdapterId(""));
        Assert.Equal(0x80867d51u, Unison.Server.VideoWorker.AdapterId("80867D51"));
        Assert.Equal(0u, Unison.Server.VideoWorker.AdapterId("00000000"));
        Assert.Throws<ArgumentException>(() => Unison.Server.VideoWorker.AdapterId("bad"));
    }

    [Fact]
    public async Task Video_worker_enforces_capacity_and_releases_slots_without_starting_a_process()
    {
        using var worker = new Unison.Server.VideoWorker(1, 0);
        await using (await worker.OpenAsync(480, CancellationToken.None))
        {
            await Assert.ThrowsAsync<System.IO.IOException>(() => worker.OpenAsync(720, CancellationToken.None));
        }
        await using var again = await worker.OpenAsync(720, CancellationToken.None);
        using var disabled = new Unison.Server.VideoWorker(0, 0);
        Assert.Equal(0, disabled.Capacity);
        await Assert.ThrowsAsync<System.IO.IOException>(() => disabled.OpenAsync(480, CancellationToken.None));
    }

    [Theory]
    [InlineData(null, 0u)]
    [InlineData("AUTO", 0u)]
    [InlineData("8086:7d51", 0x80867d51u)]
    [InlineData("10DE:28BA", 0x10de28bau)]
    public void Encoder_selection_uses_pci_ids(string? setting, uint expected) =>
        Assert.Equal(expected, Unison.Host.WindowsCodec.ParseAdapter(setting));

    [Theory]
    [InlineData("0000:0000")]
    [InlineData("10de:")]
    [InlineData("10de-28ba")]
    [InlineData("gpu0")]
    public void Encoder_selection_rejects_bad_settings(string setting) =>
        Assert.Throws<ArgumentException>(() => Unison.Host.WindowsCodec.ParseAdapter(setting));

    [Fact]
    public void Direct_bgra_to_nv12_conversion_matches_bt601_and_canvas_path()
    {
        const int w = 64, h = 48;
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bgra[i] = (byte)((x * 4) & 255);
                bgra[i + 1] = (byte)((y * 5) & 255);
                bgra[i + 2] = (byte)(((x + y) * 3) & 255);
                bgra[i + 3] = 255;
            }
        }
        byte[] direct = new byte[w * h * 3 / 2];
        byte[] viaBitmap = new byte[w * h * 3 / 2];
        using var canvas = new System.Drawing.Bitmap(w, h);
        Unison.Host.WindowsCodec.ConvertImage(new CapturedFrame(w, h, bgra, 1), canvas, direct);
        var pin = System.Runtime.InteropServices.GCHandle.Alloc(bgra, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            using var bmp = new System.Drawing.Bitmap(w, h, w * 4, System.Drawing.Imaging.PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject());
            Unison.Host.WindowsCodec.ConvertPixels(bmp, viaBitmap);
        }
        finally
        {
            pin.Free();
        }
        Assert.Equal(viaBitmap, direct);
    }

    [Fact]
    public async Task Hardware_encoder_pool_resets_across_sizes_and_cleans_up_when_idle()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            !System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "UnisonVideo.dll")))
            return;
        var savedTimeout = Unison.Host.WindowsCodec.IdleTimeout;
        var savedAdapter = Unison.Host.WindowsCodec.Adapter;
        Unison.Host.WindowsCodec.ReleaseIdle();
        try
        {
            Unison.Host.WindowsCodec.Adapter = "auto";
            Unison.Host.WindowsCodec.IdleTimeout = TimeSpan.FromSeconds(5);

            // Cold open + encode frame 0 at 640x360, then dispose into idle pool.
            byte[] in640 = new byte[640 * 360 * 3 / 2];
            Array.Fill(in640, (byte)0x40);
            using (var first = new Unison.Host.WindowsCodec(12, 1_000_000, 640, 360))
            {
                int n = first.Process(in640, 0, 1_000_000);
                Assert.True(n > 0);
                Assert.True(FragmentedMp4.IsKey(first.Output.AsSpan(0, n).ToArray()));
            }
            Assert.True(Unison.Host.WindowsCodec.HasIdle);

            // Reopen same size (640x360): must reuse pooled encoder and emit a fresh IDR keyframe.
            using (var same = new Unison.Host.WindowsCodec(12, 1_000_000, 640, 360))
            {
                Assert.False(Unison.Host.WindowsCodec.HasIdle);
                int n = same.Process(in640, 0, 1_000_000);
                Assert.True(n > 0);
                Assert.True(FragmentedMp4.IsKey(same.Output.AsSpan(0, n).ToArray()));
            }
            Assert.True(Unison.Host.WindowsCodec.HasIdle);

            // Reopen different size (960x540): must reconfigure pooled encoder and emit a fresh IDR keyframe.
            byte[] in960 = new byte[960 * 540 * 3 / 2];
            Array.Fill(in960, (byte)0x70);
            using (var diff = new Unison.Host.WindowsCodec(12, 1_500_000, 960, 540))
            {
                int n = diff.Process(in960, 0, 1_500_000);
                Assert.True(n > 0);
                Assert.True(FragmentedMp4.IsKey(diff.Output.AsSpan(0, n).ToArray()));
            }
            Assert.True(Unison.Host.WindowsCodec.HasIdle);

            // Bounded idle timeout releases the pooled encoder automatically.
            Unison.Host.WindowsCodec.IdleTimeout = TimeSpan.FromMilliseconds(100);
            using (var trigger = new Unison.Host.WindowsCodec(12, 1_000_000, 640, 360))
            {
                int n = trigger.Process(in640, 0, 1_000_000);
                Assert.True(n > 0);
            }
            for (int i = 0; i < 30 && Unison.Host.WindowsCodec.HasIdle; i++)
                await Task.Delay(50);
            Assert.False(Unison.Host.WindowsCodec.HasIdle);
        }
        finally
        {
            Unison.Host.WindowsCodec.IdleTimeout = savedTimeout;
            Unison.Host.WindowsCodec.Adapter = savedAdapter;
            Unison.Host.WindowsCodec.ReleaseIdle();
        }
    }

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(0, 0)]
    [InlineData(int.MaxValue, int.MaxValue)]
    [InlineData(8000, 4001)]
    public void Shared_surface_rejects_invalid_dimensions(int width, int height)
    {
        Assert.Throws<System.IO.InvalidDataException>(() =>
            Unison.Host.WindowsAppCapture.Bytes(new VideoSurface(width, height)));
    }

    [Fact]
    public void Slow_capture_leaves_the_app_time_to_process_input()
    {
        Assert.Equal(84, AppVideo.SampleInterval(12, 10));
        Assert.Equal(140, AppVideo.SampleInterval(12, 70));
        Assert.Equal(350, AppVideo.SampleInterval(12, 250));
    }

    [Theory]
    [InlineData(800, 600, 3840, 2160, 800, 600)]
    [InlineData(1920, 1080, 1280, 720, 1280, 720)]
    [InlineData(1080, 1920, 1280, 720, 405, 720)]
    [InlineData(800, 600, 0, 300, 400, 300)]
    [InlineData(800, 600, 0, 0, 800, 600)]
    [InlineData(3840, 1600, 1280, 720, 1280, 533)]
    public void Resolution_is_a_bound(int w, int h, int maxWidth, int maxHeight, int width, int height)
    {
        Assert.Equal(new VideoSize(width, height), new VideoSize(w, h).Fit(maxWidth, maxHeight));
    }

    [Fact]
    public void Storage_target_tracks_the_fitted_h264_rate()
    {
        var settings = VideoSettings.Parse("balanced");
        var target = settings.EstimateMp4(new VideoSize(1600, 900));
        Assert.Equal(new VideoSize(1280, 720), target.Size);
        Assert.Equal(1.769472, target.Mbps, 6);
        Assert.Equal(13.27104, target.MegabytesPerMinute, 5);
        var small = settings.EstimateMp4(new VideoSize(800, 600));
        Assert.Equal(1.152, small.Mbps, 6);
        Assert.Equal(8.64, small.MegabytesPerMinute, 5);
    }

    [Fact]
    public void Odd_and_small_sources_are_padded_without_stretching()
    {
        var source = new VideoSize(501, 399);
        Assert.Equal(new VideoSize(502, 400), source.Canvas(2));
        Assert.Equal(new VideoSize(512, 400), source.Canvas(16));
        Assert.Equal(source, source.Fit(512, 400));
        Assert.Equal(new VideoSize(160, 96), new VideoSize(42, 15).Canvas(16));
        Assert.Equal(new VideoSize(1080, 1920), new VideoSize(1080, 1920).RecordingFit(3840, 2160));
        Assert.Equal(1920, VideoSettings.Parse("Detailed").Width);
        Assert.Equal(1920, VideoSettings.Parse("30,3840,90").RecordingTarget().Limit.Width);
        Assert.Equal(854, VideoSettings.Parse("Compact").Width);
        Assert.Equal(1280, VideoSettings.Parse("Smooth").Width);
    }

    [Fact]
    public void Desktop_adapts_only_for_auto_and_recovers_with_bandwidth()
    {
        var delivery = new DesktopDelivery();
        var request = new ScreenRequest(0, 1280, 15, 720, true);
        Assert.Equal(request, ScreenWire.DecodeRequest(ScreenWire.Encode(request)));
        for (int t = 0; t <= 2600; t += 50) delivery.Observe(400000, t);
        Assert.Equal(request with { MaxWidth = 640, MaxHeight = 360 }, delivery.Limit(request));
        var fixedSize = request with { Adaptive = false };
        Assert.Equal(fixedSize, delivery.Limit(fixedSize));
        for (int t = 2650; t <= 3200; t += 50) delivery.Observe(600000, t);
        Assert.Equal(50, delivery.Percent);
        for (int t = 3250; t <= 4600; t += 50) delivery.Observe(1100000, t);
        Assert.Equal(75, delivery.Percent);
        for (int t = 4650; t <= 6600; t += 50) delivery.Observe(1500000, t);
        Assert.Equal(request, delivery.Limit(request));
    }

    [Fact]
    public void Desktop_bitrate_changes_before_resolution_and_idle_time_does_not_confirm_a_resize()
    {
        var delivery = new DesktopDelivery();
        var request = new ScreenRequest(0, 1280, 30, 720, true);
        delivery.Observe(300000, 0);
        Assert.Equal(300000, delivery.TargetBitrate(request, 300000, 0));
        Assert.Equal(request, delivery.Limit(request));
        delivery.Observe(300000, 9000);
        Assert.Equal(request, delivery.Limit(request));
        for (int t = 9050; t <= 13100; t += 50) delivery.Observe(300000, t);
        Assert.Equal(50, delivery.Percent);
        for (int t = 13150; t <= 14500; t += 50)
        {
            delivery.Observe(2200000, t);
            Assert.NotEqual(75, delivery.Percent);
        }
        Assert.Equal(100, delivery.Percent);
    }

    [Fact]
    public void Desktop_skips_the_middle_encoder_on_a_slow_start()
    {
        var sizing = new DesktopResolution();
        for (int t = 0; t <= 1500; t += 50)
        {
            sizing.Observe(t < 400 ? 1500000 : 400000, t);
            Assert.NotEqual(75, sizing.Percent);
        }
        Assert.Equal(50, sizing.Percent);
    }

    [Fact]
    public void Desktop_keeps_the_middle_tier_through_repeated_short_cuts_and_probes()
    {
        var sizing = new DesktopResolution();
        for (int t = 0; t < 3000; t += 50) sizing.Observe(1500000, t);
        for (int t = 3000; t <= 12000; t += 50)
        {
            sizing.Observe(t % 3000 < 1600 ? 400000 : 1600000, t);
            if (t >= 3800) Assert.Equal(75, sizing.Percent);
        }
    }

    [Fact]
    public void Desktop_resolution_lengthens_full_upgrade_hold_after_failed_540_to_720_retry()
    {
        var sizing = new DesktopResolution();
        int t = 0;
        for (; t < 3000; t += 50) sizing.Observe(1500000, t);
        // Step down to 540p, upgrade to 720p after 1.75 s, then quickly fall back to 540p.
        for (int end = t + 800; t < end; t += 50) sizing.Observe(950000, t);
        Assert.Equal(75, sizing.Percent);
        for (int end = t + 1850; t < end; t += 50) sizing.Observe(1500000, t);
        Assert.Equal(100, sizing.Percent);
        for (int end = t + 800; t < end; t += 50) sizing.Observe(950000, t);
        Assert.Equal(75, sizing.Percent);

        // A second 2 s high window is now rejected; sustained 4 s high bandwidth restores 720p.
        for (int end = t + 2500; t < end; t += 50) sizing.Observe(1500000, t);
        Assert.Equal(75, sizing.Percent);
        for (int end = t + 2000; t < end; t += 50) sizing.Observe(1500000, t);
        Assert.Equal(100, sizing.Percent);
    }

    [Fact]
    public void Desktop_delivery_paces_constrained_keyframes_without_throttling_direct_streams()
    {
        var constrained = new DesktopDelivery();
        var auto = new ScreenRequest(0, 1280, 30, 720, Adaptive: true);
        // On a constrained ~1.1 Mbps link, a 30 KiB keyframe overshoots the tighter burst budget and paces.
        Assert.Equal(0, constrained.RecordSent(auto, 2000, 1_100_000, 0));
        double pace = constrained.RecordSent(auto, 30_000, 1_100_000, 33);
        Assert.InRange(pace, 1.0, 120.0);

        // On a direct ~2.5 Mbps link, a 50 KiB keyframe fits comfortably within the 250 ms burst budget (0 pacing).
        var direct = new DesktopDelivery();
        Assert.Equal(0, direct.RecordSent(auto, 4000, 2_500_000, 0));
        Assert.Equal(0, direct.RecordSent(auto, 50_000, 2_500_000, 33));
    }

    [Fact]
    public void Desktop_backoff_uses_measured_payload_rate_before_a_second_of_queue_builds()
    {
        var feedback = new VideoFeedback();
        for (uint i = 0; i < 4; i++)
            Assert.Null(feedback.ObserveDesktop(i * 3000, TimeSpan.FromMilliseconds(i * 60), 4000));
        Assert.Equal(384000, feedback.ObserveDesktop(12000, TimeSpan.FromMilliseconds(240), 4000));
        Assert.Null(feedback.ObserveDesktop(9000, TimeSpan.FromMilliseconds(260), 80000));
        Assert.Null(feedback.ObserveDesktop(180000, TimeSpan.FromSeconds(3), 80000));
        for (uint i = 1; i < 7; i++)
            Assert.Null(feedback.ObserveDesktop(180000 + i * 3000, TimeSpan.FromMilliseconds(3000 + 33 * i), 1200));
        Assert.Equal(422400, feedback.ObserveDesktop(201000, TimeSpan.FromMilliseconds(3231), 1200));
        int? recovered = null;
        for (uint i = 8; i <= 84; i++)
            recovered = feedback.ObserveDesktop(180000 + i * 3000, TimeSpan.FromMilliseconds(3000 + 33 * i), 1200) ?? recovered;
        Assert.Equal(622400, recovered);
    }

    [Fact]
    public void Desktop_feedback_ignores_short_jitter_and_caps_repeated_backoff()
    {
        var feedback = new VideoFeedback();
        int? last = null;
        for (uint i = 0; i <= 10; i++)
        {
            long arrival = i * 33 + (i == 6 ? 25 : 0);
            last = feedback.ObserveDesktop(i * 3000, TimeSpan.FromMilliseconds(arrival), 1000) ?? last;
        }
        Assert.Equal(1650000, last);
        for (uint i = 11; i <= 40; i++)
            last = feedback.ObserveDesktop(i * 3000, TimeSpan.FromMilliseconds(i * 100), 2000) ?? last;
        Assert.Equal(250000, last);
    }

    [Fact]
    public void Desktop_feedback_does_not_keep_cutting_rate_after_one_isolated_stall()
    {
        var feedback = new VideoFeedback();
        feedback.ObserveDesktop(0, TimeSpan.Zero, 8000);
        int reductions = 0;
        for (uint i = 1; i <= 90; i++)
        {
            if (feedback.ObserveDesktop(i * 3000, TimeSpan.FromMilliseconds(210 + i * 1000d / 30), 8000) != null)
                reductions++;
        }
        Assert.Equal(1, reductions);
    }

    [Fact]
    public void Desktop_feedback_backs_off_on_sustained_moderate_queue_creep()
    {
        var feedback = new VideoFeedback();
        int? last = null;
        // ~40 ms backlog growth per 220 ms window (below the 65 ms single-window severe threshold,
        // modeling moderate oversubscription such as ~600 kbps on a 500 kbps link).
        for (uint i = 0; i <= 30; i++)
        {
            double arrivalMs = i * 39.0;
            last = feedback.ObserveDesktop(i * 3000, TimeSpan.FromMilliseconds(arrivalMs), 2500) ?? last;
        }
        Assert.NotNull(last);
        Assert.InRange(last!.Value, 250000, 500000);
    }

    [Fact]
    public void Desktop_feedback_dampens_double_backoff_within_one_rtt_and_preserves_fast_recovery()
    {
        var feedback = new VideoFeedback();
        int rate = 1500000;
        double now = 0;
        uint ts = 0;
        // Two back-to-back severe windows within 450 ms at ~1350 kbps goodput (simulating a
        // transient burst on a 1500 kbps link before the first REMB takes effect).
        feedback.ObserveDesktop(ts, TimeSpan.FromMilliseconds(now), 6000);
        for (int i = 1; i <= 8; i++)
        {
            ts += 3000;
            now += 58; // +24.7 ms/frame -> ~99 ms growth per 4-frame (232 ms) window
            int? update = feedback.ObserveDesktop(ts, TimeSpan.FromMilliseconds(now), 9780);
            if (update is int r) rate = r;
        }
        // Should step down once to 540p range (~972k), not double-drop below 500k (360p) within one RTT.
        Assert.InRange(rate, 750000, 1150000);

        // Drain backlog and verify fast recovery above the 1350 kbps full-resolution threshold.
        ts += 180000;
        now += 2500;
        feedback.ObserveDesktop(ts, TimeSpan.FromMilliseconds(now), 2000);
        for (int i = 1; i <= 150; i++)
        {
            ts += 3000;
            now += 33.33;
            int? update = feedback.ObserveDesktop(ts, TimeSpan.FromMilliseconds(now), 2000);
            if (update is int r) rate = r;
        }
        Assert.True(rate >= 1350000, $"Expected fast recovery to >= 1350000 bps, got {rate}.");
    }

    [Fact]
    public void Desktop_feedback_ignores_persistent_twenty_millisecond_jitter_without_false_drop()
    {
        var feedback = new VideoFeedback();
        int minRate = 1500000;
        int current = 1500000;
        for (uint i = 0; i <= 240; i++)
        {
            double jitter = (i % 4) switch { 1 => 20, 2 => -20, 3 => 15, _ => -15 };
            double arrivalMs = Math.Max(0, i * 33.333 + jitter);
            if (feedback.ObserveDesktop(i * 3000, TimeSpan.FromMilliseconds(arrivalMs), 5000) is int r)
            {
                current = r;
                minRate = Math.Min(minRate, r);
            }
        }
        Assert.Equal(1500000, minRate);
        Assert.True(current > 2000000, $"Expected rate to grow under jitter-only link, got {current}.");
    }

    [Fact]
    public void Desktop_startup_ramp_waits_for_first_frame_and_paces_only_adaptive_overshoot()
    {
        var delivery = new DesktopDelivery();
        var auto = new ScreenRequest(0, 1280, 30, 720, Adaptive: true);
        var fixedReq = auto with { Adaptive = false };

        // Fixed settings bypass startup ramp and overshoot pacing completely.
        Assert.Equal(1500000, delivery.TargetBitrate(fixedReq, 1500000, 0));
        Assert.Equal(0, delivery.RecordSent(fixedReq, 60000, 350000, 0));

        // Even after a 2.5 s cold encoder open, an Auto stream starts at 350 kbps until frames flow.
        var adaptiveDelivery = new DesktopDelivery();
        Assert.Equal(350000, adaptiveDelivery.TargetBitrate(auto, 1500000, 2500));

        // Compliant direct-LAN style stream steps cleanly 350k -> 600k -> 950k -> peerBitrate with 0 pacing delay.
        double t = 2500;
        for (int i = 0; i < 21; i++, t += 33.34)
        {
            int target = adaptiveDelivery.TargetBitrate(auto, 1500000, t);
            Assert.Equal(350000, target);
            Assert.Equal(0, adaptiveDelivery.RecordSent(auto, 1200, target, t));
        }
        Assert.Equal(600000, adaptiveDelivery.TargetBitrate(auto, 1500000, t));
        for (int i = 0; i < 21; i++, t += 33.34)
        {
            int target = adaptiveDelivery.TargetBitrate(auto, 1500000, t);
            Assert.Equal(600000, target);
            Assert.Equal(0, adaptiveDelivery.RecordSent(auto, 2000, target, t));
        }
        Assert.Equal(950000, adaptiveDelivery.TargetBitrate(auto, 1500000, t));
        for (int i = 0; i < 21; i++, t += 33.34)
        {
            int target = adaptiveDelivery.TargetBitrate(auto, 1500000, t);
            Assert.Equal(950000, target);
            Assert.Equal(0, adaptiveDelivery.RecordSent(auto, 3000, target, t));
        }
        Assert.Equal(1500000, adaptiveDelivery.TargetBitrate(auto, 1500000, t));
        // Lower peerBitrate always wins over startup cap.
        Assert.Equal(300000, adaptiveDelivery.TargetBitrate(auto, 300000, 2600));

        // Severe encoder CBR overshoot during startup triggers bounded pacing (<= 120 ms).
        var overshootDelivery = new DesktopDelivery();
        double maxPace = 0;
        for (int i = 0; i < 10; i++)
        {
            double pace = overshootDelivery.RecordSent(auto, 10000, 350000, i * 33.33);
            maxPace = Math.Max(maxPace, pace);
        }
        Assert.InRange(maxPace, 1.0, 120.0);
    }

    [Fact]
    public void Feedback_reduces_queue_pressure_then_recovers_and_ignores_stale_timestamps()
    {
        VideoFeedback feedback = new();
        int? At(uint timestamp, int ms) => feedback.Observe(timestamp, TimeSpan.FromMilliseconds(ms));
        Assert.Null(At(0, 0));
        Assert.Equal(1000000, At(90000, 1200));
        Assert.Null(At(89999, 1400));
        Assert.Equal(1100000, At(180000, 2000));
        Assert.Null(At(180000, 4000));
        Assert.Null(At(900000, 12000));
        Assert.Equal(1210000, At(990000, 13000));
    }

    [Fact]
    public void Feedback_handles_rtp_wrap_and_caps_rate()
    {
        VideoFeedback feedback = new();
        uint timestamp = uint.MaxValue - 89999;
        Assert.Null(feedback.Observe(timestamp, TimeSpan.Zero));
        Assert.Equal(1650000, feedback.Observe(0, TimeSpan.FromSeconds(1)));
        int? last = null;
        for (int i = 1; i < 30; i++)
            last = feedback.Observe((uint)i * 180000, TimeSpan.FromSeconds(1 + i * 2)) ?? last;
        Assert.Equal(4000000, last);
    }

    [Fact]
    public async Task Video_sink_finalizes_after_cancellation_and_does_not_duplicate_idle_frames()
    {
        using CancellationTokenSource stop = new();
        using Sink file = new();
        int count = 0;
        var result = await AppVideo.WriteAsync(
            new VideoSettings(30),
            (previous, token) =>
            {
                if (++count == 3)
                    stop.Cancel();
                return Task.FromResult(new CapturedFrame(10, 10, count == 2 ? [] : new byte[] { 1 }, count));
            },
            () => true,
            stop.Token,
            video: file
        );
        Assert.Null(result.Problem);
        Assert.Equal(2, result.Frames);
        Assert.Equal(123, result.Bytes);
        Assert.Equal(0, file.Times[0]);
        Assert.True(file.Times[1] > 0);
        Assert.True(file.End >= file.Times[1]);
    }

    [Fact]
    public async Task Recording_captures_the_next_change_during_encoder_startup()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var captured = new ManualResetEventSlim();
        using var file = new Sink { WaitForNext = captured };
        var result = await AppVideo.WriteAsync(
            new VideoSettings(30),
            (previous, _) =>
            {
                if (previous != 0)
                {
                    captured.Set();
                    stop.Cancel();
                }
                return Task.FromResult(new CapturedFrame(10, 10, [1], previous + 1));
            },
            () => true,
            stop.Token,
            file
        );
        Assert.Null(result.Problem);
        Assert.Equal(2, result.Frames);
        Assert.Equal(2, file.Times.Count);
        Assert.Equal(0, file.Times[0]);
        Assert.True(file.Times[1] > 0);
    }

    [Fact]
    public async Task Failed_encoder_startup_does_not_count_an_unwritten_frame()
    {
        using var stop = new CancellationTokenSource();
        using var file = new Sink { FailStartup = true };
        var result = await AppVideo.WriteAsync(
            new VideoSettings(),
            (_, _) =>
            {
                stop.Cancel();
                return Task.FromResult(new CapturedFrame(10, 10, [1], 1));
            },
            () => true,
            stop.Token,
            file
        );
        Assert.Equal("No encoder", result.Problem);
        Assert.Equal(0, result.Frames);
        Assert.Equal(0, result.PixelBytes);
    }

    private sealed class Sink : IVideoFile
    {
        internal readonly List<long> Times = [];
        internal long End = -1;
        public long Length => End < 0 ? 0 : 123;

        internal bool FailStartup { get; init; }
        internal ManualResetEventSlim? WaitForNext { get; init; }

        public void Append(CapturedFrame frame, long ticks)
        {
            if (FailStartup)
                throw new InvalidOperationException("No encoder");
            if (ticks == 0 && WaitForNext != null)
                Assert.True(WaitForNext.Wait(TimeSpan.FromSeconds(3)));
            Times.Add(ticks);
        }

        public void Finish(long ticks) => End = ticks;

        public void Dispose() { }
    }
}
