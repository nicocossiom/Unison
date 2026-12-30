using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Unison.Host;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Desktop;

internal enum DesktopFrameKind : byte
{
    Presented,
    Advanced,
    Dropped,
    SkippedRecovery,
}

internal readonly record struct DesktopFrameTrace(
    long Received,
    long Begin,
    long NativeDecodeTicks,
    long CompositorTicks,
    long ShowTicks,
    long Done,
    DesktopFrameKind Kind
);

internal sealed class WindowsVideoPlayer(bool useSharedTexture = true) : IRunVideoPlayer
{
    private const int ChannelCapacity = 16;
    private const int MaxConsecutiveAdvances = 12;
    private const double MaxAdvanceSpanMs = 100;

    internal Action<long, long, long>? FrameTiming { get; init; }
    internal Action<DesktopFrameTrace>? FrameTracing { get; init; }

    public async Task PlayAsync(string offer, Func<string, Task> answer, Func<VideoPicture, Task> show, CancellationToken stop,
        Func<bool>? hostWaiting = null)
    {
        using var peer = new VideoPeer();
        using var decoder = new CompositionDecoder(useSharedTexture);
        var frames = Channel.CreateBounded<(byte[] Data, long Received)>(
            new BoundedChannelOptions(ChannelCapacity) { SingleReader = true, AllowSynchronousContinuations = false }
        );
        var feedback = new DesktopPacketFeedback();
        peer.ObservePackets(feedback.Receive);
        int dropped = 0;
        peer.Received = (data, _) =>
        {
            if (!frames.Writer.TryWrite((data, Stopwatch.GetTimestamp())))
                Interlocked.Exchange(ref dropped, 1);
        };
        await answer(peer.Answer(offer)).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var reporting = ReportAsync(peer, feedback, lifetime.Token);
        int skipped = 0;
        long lastPresented = 0;
        bool recovering = false;
        long lastRequest = 0;
        void RequestKeyframe()
        {
            long now = Stopwatch.GetTimestamp();
            if (lastRequest != 0 && Stopwatch.GetElapsedTime(lastRequest, now).TotalMilliseconds < 350) return;
            peer.RequestKeyframe();
            lastRequest = now;
        }
        int decodeFailures = 0;
        bool started = false;
        try
        {
            while (true)
            {
                // An unchanged desktop can legitimately send nothing for minutes.
                // Keep one outstanding read and check the transport while the picture is static.
                var read = frames.Reader.ReadAsync(lifetime.Token).AsTask();
                long waitingSince = Stopwatch.GetTimestamp();
                while (!read.IsCompleted)
                {
                    try
                    {
                        await read.WaitAsync(TimeSpan.FromMilliseconds(recovering ? 400 : 2000), stop).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        if (!peer.Open && started)
                            throw new IOException("The video connection closed.");
                        if (peer.Open && hostWaiting?.Invoke() == true)
                            waitingSince = Stopwatch.GetTimestamp();
                        else if ((!started || recovering) && Stopwatch.GetElapsedTime(waitingSince).TotalSeconds >= 15)
                            throw new TimeoutException("No video received. Check that the Host and viewer can connect.");
                        else if (recovering && peer.Open)
                            RequestKeyframe();
                    }
                }
                var frame = await read.ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                if (Interlocked.Exchange(ref dropped, 0) != 0)
                {
                    while (frames.Reader.TryRead(out _)) { }
                    RequestKeyframe();
                    recovering = true;
                    long now = Stopwatch.GetTimestamp();
                    FrameTracing?.Invoke(new(frame.Received, now, 0, 0, 0, now, DesktopFrameKind.Dropped));
                    continue;
                }
                if (recovering && !IsKey(frame.Data))
                {
                    RequestKeyframe();
                    long now = Stopwatch.GetTimestamp();
                    FrameTracing?.Invoke(new(frame.Received, now, 0, 0, 0, now, DesktopFrameKind.SkippedRecovery));
                    continue;
                }
                recovering = false;
                long begin = Stopwatch.GetTimestamp();
                VideoPicture? picture;
                try
                {
                    // Preserve inter-frame references, but skip compositor presentation when
                    // newer frames are already queued. Bound consecutive skips by count and time.
                    if (skipped < MaxConsecutiveAdvances
                        && (lastPresented == 0 || Stopwatch.GetElapsedTime(lastPresented, begin).TotalMilliseconds < MaxAdvanceSpanMs)
                        && frames.Reader.TryPeek(out _))
                    {
                        await decoder.AdvanceAsync(frame.Data).ConfigureAwait(false);
                        long doneAdv = Stopwatch.GetTimestamp();
                        FrameTracing?.Invoke(new(frame.Received, begin, doneAdv - begin, 0, 0, doneAdv, DesktopFrameKind.Advanced));
                        skipped++;
                        continue;
                    }
                    skipped = 0;
                    picture = await decoder.DecodeDesktopAsync(frame.Data).ConfigureAwait(false);
                }
                catch (InvalidDataException) when (++decodeFailures <= 3 && peer.Open)
                {
                    // A missing RTP fragment can invalidate every dependent picture.
                    // Discard the decoder's references and resume at a new IDR frame.
                    decoder.Reset();
                    recovering = true;
                    RequestKeyframe();
                    continue;
                }
                if (picture == null)
                    continue;
                decodeFailures = 0;
                started = true;
                long afterPresent = Stopwatch.GetTimestamp();
                try
                {
                    FrameTiming?.Invoke(frame.Received, begin, afterPresent);
                    await show(picture).ConfigureAwait(false);
                    long done = Stopwatch.GetTimestamp();
                    lastPresented = done;
                    FrameTracing?.Invoke(new(
                        frame.Received,
                        begin,
                        decoder.LastNativeDecodeTicks,
                        decoder.LastCompositorTicks,
                        done - afterPresent,
                        done,
                        DesktopFrameKind.Presented
                    ));
                }
                catch
                {
                    picture.Dispose();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new TimeoutException("No video received. Check that the Host and viewer can connect.");
        }
        finally
        {
            lifetime.Cancel();
            await reporting.ConfigureAwait(false);
        }
    }

    private static async Task ReportAsync(VideoPeer peer, DesktopPacketFeedback feedback, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        int sent = 0;
        long lastSent = 0, priorPackets = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                int rate = feedback.ReadRate(out long packets);
                if (packets == priorPackets) continue;
                priorPackets = packets;
                // REMB is unreliable. Repeat the current limit during motion.
                long now = Stopwatch.GetTimestamp();
                if (peer.Open && (rate != sent || Stopwatch.GetElapsedTime(lastSent, now).TotalSeconds >= 1))
                {
                    peer.RequestBitrate(rate);
                    sent = rate;
                    lastSent = now;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (InvalidOperationException) when (stop.IsCancellationRequested || !peer.Open) { }
    }

    static bool IsKey(byte[] data)
    {
        for (int i = 3; i < data.Length; i++)
            if (data[i - 3] == 0 && data[i - 2] == 0 && data[i - 1] == 1 && (data[i] & 31) == 5)
                return true;
        return false;
    }

    internal static void Draw(WriteableBitmap bitmap, byte[] nv) => Nv12.Draw(bitmap, nv);
}
