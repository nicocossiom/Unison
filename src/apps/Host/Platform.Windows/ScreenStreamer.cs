using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

// The authenticated SCREEN stream carries only signaling and capture metadata.
internal sealed class ScreenStreamer(Stream stream)
{
    private ScreenRequest? request;

    public async Task RunAsync(CancellationToken stop)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            if (!Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("Desktop video requires a 64-bit Host.");
            using var peer = new VideoPeer();
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(30));
                var token = handshake.Token;
                await ScreenWire.WriteAsync(stream, ScreenMessage.Offer, ScreenWire.EncodeWaiting(peer.Offer(desktop: true)), token);
                while (true)
                {
                    var (kind, data) = await ScreenWire.ReadAsync(stream, token);
                    if (kind == ScreenMessage.Request)
                        request = ScreenWire.DecodeRequest(data);
                    else if (kind == ScreenMessage.Answer && request != null)
                    {
                        peer.Connect(ScreenWire.DecodeWaiting(data));
                        break;
                    }
                    else
                        throw new InvalidDataException("Invalid desktop negotiation.");
                }
                while (!peer.Open)
                    await Task.Delay(20, token);
            }
            var read = ReadAsync(ended.Token);
            var send = Task.Factory.StartNew(
                () => SendLoop(peer, ended.Token),
                ended.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            try
            {
                await await Task.WhenAny(read, send);
            }
            finally
            {
                ended.Cancel();
                try
                {
                    await Task.WhenAll(read, send);
                }
                catch (Exception) when (ended.IsCancellationRequested) { }
            }
        }
        catch (EndOfStreamException) { }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            HostLog.Write("Desktop video ended: " + e.Message);
            await ScreenWire.WriteAsync(
                stream,
                ScreenMessage.Waiting,
                ScreenWire.EncodeWaiting("Desktop video unavailable: " + e.Message),
                stop
            );
        }
    }

    private async Task ReadAsync(CancellationToken token)
    {
        while (true)
        {
            var (kind, data) = await ScreenWire.ReadAsync(stream, token);
            if (kind != ScreenMessage.Request)
                throw new InvalidDataException("Expected a desktop request.");
            Volatile.Write(ref request, ScreenWire.DecodeRequest(data));
        }
    }

    private void SendLoop(VideoPeer peer, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        string waiting = "";
        var delivery = new DesktopDelivery();
        using var pacing = new FramePacer();
        ScreenCanvas? canvas = null;
        try
        {
            while (peer.Open && !token.IsCancellationRequested)
            {
                var active = Volatile.Read(ref request)!;
                int fps = Math.Max(1, Math.Min(active.MaxFps, 30));
                long intervalTicks = Stopwatch.Frequency / fps;
                var limited = delivery.Limit(active);
                int canvasPercent = delivery.Percent;
                // Construct the replacement canvas before releasing the old one so same-monitor
                // adaptive resizes keep the D3D11 device, DXGI duplication and GPU scalers alive.
                var nextCanvas = new ScreenCanvas(limited);
                canvas?.Dispose();
                canvas = nextCanvas;
                var f = canvas.Format;
                ScreenWire.WriteAsync(stream, ScreenMessage.Format, ScreenWire.Encode(f), token).GetAwaiter().GetResult();
                using var codec = new WindowsCodec(
                    fps,
                    delivery.TargetBitrate(active, peer.Bitrate, clock.Elapsed.TotalMilliseconds),
                    f.Width,
                    f.Height
                );
                byte[] pixels = new byte[f.Width * f.Height * 3 / 2];
                byte[] previous = new byte[pixels.Length];
                bool key = true;
                bool hasFrame = false;
                long nextCapture = 0;
                while (peer.Open && active == Volatile.Read(ref request) && canvas.StillFits())
                {
                    token.ThrowIfCancellationRequested();
                    if (delivery.Percent != canvasPercent)
                        break;
                    key |= peer.TakeKeyRequest();
                    if (!key)
                    {
                        long now = Stopwatch.GetTimestamp();
                        if (now < nextCapture)
                        {
                            pacing.WaitUntil(nextCapture, () =>
                                !peer.Open || active != Volatile.Read(ref request) || peer.HasKeyRequest, token);
                            continue;
                        }
                    }
                    long tCapStart = Stopwatch.GetTimestamp();
                    string reason = canvas.CaptureNv12(pixels, Math.Min(50, 1000 / fps), needInitial: !hasFrame);
                    if (reason != waiting)
                    {
                        waiting = reason;
                        ScreenWire.WriteAsync(stream, ScreenMessage.Waiting, ScreenWire.EncodeWaiting(reason), token).GetAwaiter().GetResult();
                        key = true;
                    }
                    if (reason.Length > 0)
                    {
                        if (token.WaitHandle.WaitOne(500))
                            token.ThrowIfCancellationRequested();
                        continue;
                    }
                    key |= peer.TakeKeyRequest();
                    bool changed = !canvas.Unchanged && (!hasFrame || !pixels.AsSpan().SequenceEqual(previous));
                    // GDI returns immediately even for a static screen. Pace identical captures
                    // too, while letting DXGI wait directly for changes when it timed out.
                    if (!canvas.Unchanged && !changed && !key)
                        nextCapture = tCapStart + intervalTicks;
                    if (changed || (key && hasFrame))
                    {
                        byte[] input = changed ? pixels : previous;
                        long ticks = clock.Elapsed.Ticks;
                        double nowMs = ticks / (double)TimeSpan.TicksPerMillisecond;
                        int targetRate = delivery.TargetBitrate(active, peer.Bitrate, nowMs);
                        int count = codec.Process(input, ticks, targetRate, key);
                        if (count > 0)
                        {
                            peer.Send(codec.Output, count, unchecked((uint)(ticks * 9 / 1000)));
                            double sentMs = clock.Elapsed.TotalMilliseconds;
                            if (active.Adaptive) delivery.Observe(peer.Bitrate, sentMs);
                            double overshootMs = delivery.RecordSent(active, count, targetRate, sentMs);
                            if (changed)
                            {
                                (pixels, previous) = (previous, pixels);
                                hasFrame = true;
                            }
                            long sendDone = Stopwatch.GetTimestamp();
                            long acquired = canvas.LastAcquiredTimestamp;
                            long pres = canvas.LastPresentTime;
                            long frameStart = acquired > tCapStart ? acquired : tCapStart;
                            // Anchor the next frame deadline just past DWM's present timestamp when the frame is fresh
                            // so capture grabs the newly presented refresh instead of racing ahead and sampling a stale one.
                            long oneRefresh = Stopwatch.Frequency / 60;
                            long vblankMargin = Stopwatch.Frequency / 1000;
                            nextCapture = pres > 0 && pres <= frameStart && (frameStart - pres) <= oneRefresh
                                ? pres + intervalTicks + vblankMargin
                                : frameStart + intervalTicks;
                            if (overshootMs > 0)
                            {
                                long paceTarget = sendDone + (long)(overshootMs * Stopwatch.Frequency / 1000.0);
                                if (paceTarget > nextCapture)
                                    nextCapture = paceTarget;
                            }
                            key = false;
                        }
                    }
                }
            }
        }
        finally
        {
            canvas?.Dispose();
        }
    }

    private sealed class FramePacer : IDisposable
    {
        private const uint HighResolution = 0x00000002;
        private const uint TimerAllAccess = 0x1F0003;
        private IntPtr _timer = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, HighResolution, TimerAllAccess);
        private readonly IntPtr[] _handles = new IntPtr[2];

        public void WaitUntil(long targetTimestamp, Func<bool> wakeEarly, CancellationToken token)
        {
            while (!token.IsCancellationRequested && !wakeEarly())
            {
                long remainingTicks = targetTimestamp - Stopwatch.GetTimestamp();
                if (remainingTicks <= 0)
                    return;
                long remaining100ns = remainingTicks * 10_000_000L / Stopwatch.Frequency;
                if (remaining100ns <= 0)
                    return;
                // Cap single waits to 25 ms so resize, delivery and keyframe requests stay responsive.
                long slice100ns = Math.Min(remaining100ns, 250_000L);
                if (_timer != IntPtr.Zero)
                {
                    long due = -slice100ns;
                    if (SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                    {
                        var cancel = token.WaitHandle.SafeWaitHandle;
                        bool added = false;
                        try
                        {
                            cancel.DangerousAddRef(ref added);
                            _handles[0] = _timer;
                            _handles[1] = cancel.DangerousGetHandle();
                            WaitForMultipleObjects(2, _handles, false, 50);
                        }
                        finally
                        {
                            if (added)
                                cancel.DangerousRelease();
                        }
                        continue;
                    }
                }
                int ms = (int)Math.Max(1, slice100ns / 10_000L);
                if (token.WaitHandle.WaitOne(ms))
                    return;
            }
        }

        public void Dispose()
        {
            if (_timer != IntPtr.Zero)
            {
                CloseHandle(_timer);
                _timer = IntPtr.Zero;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(
            IntPtr timer,
            ref long dueTime,
            int period,
            IntPtr completionRoutine,
            IntPtr arg,
            [MarshalAs(UnmanagedType.Bool)] bool resume
        );

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForMultipleObjects(
            uint count,
            IntPtr[] handles,
            [MarshalAs(UnmanagedType.Bool)] bool waitAll,
            uint milliseconds
        );

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}

/// <summary>One monitor's pixels: as captured, and as the viewer has them.</summary>
internal sealed class ScreenCanvas : IDisposable
{
    private readonly Rectangle _source;
    private readonly int _monitors;
    private readonly int _width;
    private readonly int _height;
    private Bitmap? _captured;
    private Graphics? _capturing;
    private Bitmap? _scaled;
    private Graphics? _scaling;
    private readonly MonitorDuplication _duplication;
    private long _seen = -1;
    private bool _unchanged;

    // Desktop Duplication is unavailable on Windows 7. Avoid probing DXGI on every frame.
    private readonly bool _useGdi = Environment.OSVersion.Version < new Version(6, 2)
        || Environment.GetEnvironmentVariable("UNISON_DESKTOP_CAPTURE") == "gdi";

    public ScreenCanvas(ScreenRequest request)
    {
        Screen[] screens = Screen.AllScreens;
        if (screens.Length == 0)
            throw new InvalidOperationException("No monitor is available in this desktop session.");
        _monitors = screens.Length;
        Monitor = Math.Max(0, Math.Min(screens.Length - 1, request.Monitor));
        _source = WindowsDesktop.MonitorBounds(screens, Monitor);
        _duplication = MonitorDuplication.For(_source);
        var size = new VideoSize(_source.Width, _source.Height).Fit(request.MaxWidth, request.MaxHeight).RecordingFit(3840, 2160);
        _width = Math.Max(16, size.Width & ~1);
        _height = Math.Max(16, size.Height & ~1);
    }

    private void EnsureCpuBitmaps()
    {
        if (_captured != null)
            return;
        _captured = new Bitmap(_source.Width, _source.Height, PixelFormat.Format32bppRgb);
        _capturing = Graphics.FromImage(_captured);
        if (_width != _source.Width || _height != _source.Height)
        {
            _scaled = new Bitmap(_width, _height, PixelFormat.Format32bppRgb);
            _scaling = Graphics.FromImage(_scaled);
            _scaling.CompositingMode = CompositingMode.SourceCopy;
            _scaling.InterpolationMode = InterpolationMode.HighQualityBilinear;
            _scaling.PixelOffsetMode = PixelOffsetMode.HighQuality;
        }
    }

    public Bitmap Picture
    {
        get
        {
            EnsureCpuBitmaps();
            return _scaled ?? _captured!;
        }
    }

    private int Monitor { get; }

    public ScreenFormat Format => new(Monitor, _width, _height, _source.Width, _source.Height, _monitors);

    /// <summary>Whether the last capture found the monitor as it was.</summary>
    public bool Unchanged => _unchanged;
    internal long LastPresentTime => _duplication.LastPresentTime;
    internal long LastAcquiredTimestamp => _duplication.LastAcquiredTimestamp;

    /// <summary>Whether the monitors are still as they were when this canvas was made.</summary>
    public bool StillFits()
    {
        Screen[] screens = Screen.AllScreens;
        return screens.Length == _monitors && Monitor < screens.Length && WindowsDesktop.MonitorBounds(screens, Monitor) == _source;
    }

    /// <summary>
    /// Captures, scales, and converts the monitor to NV12 on the GPU when supported, falling back to CPU scaling
    /// and GDI capture when duplication or video processing is unavailable.
    /// </summary>
    public string CaptureNv12(byte[] nv12, int waitMs = 0, bool needInitial = false)
    {
        _unchanged = false;
#if VIDEOLAB_MOTION
        if (Environment.GetEnvironmentVariable("VIDEO_LAB_MOTION") == "1")
        {
            LabMotion.Draw(nv12, _width, _height);
            return "";
        }
#endif
#if NET10_0_OR_GREATER
        DuplicationResult? gpu = _useGdi ? DuplicationResult.Failed : _duplication.TryCopyNv12(nv12, _width, _height, ref _seen, waitMs, needInitial);
        if (gpu == DuplicationResult.Updated)
            return "";
        if (gpu == DuplicationResult.Same)
        {
            _unchanged = true;
            return "";
        }
        string reason = gpu == DuplicationResult.Failed ? CaptureGdi() : Capture(waitMs);
#else
        string reason = _useGdi ? CaptureGdi() : Capture(waitMs);
#endif
        if (reason.Length == 0 && !_unchanged)
            WindowsCodec.ConvertPixels(Picture, nv12);
        return reason;
    }

    private string CaptureGdi()
    {
        EnsureCpuBitmaps();
        _seen = -1;
        try
        {
            _capturing!.CopyFromScreen(_source.Location, Point.Empty, _source.Size, CopyPixelOperation.SourceCopy);
        }
        catch (Win32Exception)
        {
            return "The desktop is locked or showing a secure prompt";
        }
        if (_scaled != null)
            _scaling!.DrawImage(_captured!, 0, 0, _width, _height);
        return "";
    }

    /// <summary>Takes the monitor's pixels; why it could not (a locked or secure desktop), or an empty text.</summary>
    public string Capture(int waitMs = 0)
    {
        EnsureCpuBitmaps();
        _unchanged = false;
        BitmapData whole = _captured!.LockBits(
            new Rectangle(Point.Empty, _source.Size),
            ImageLockMode.ReadWrite,
            PixelFormat.Format32bppRgb
        );
        DuplicationResult duplicated;
        try
        {
            duplicated = _duplication.Copy(whole.Scan0, whole.Stride, ref _seen, waitMs);
        }
        finally
        {
            _captured.UnlockBits(whole);
        }
        if (duplicated == DuplicationResult.Same)
        {
            _unchanged = true;
            return "";
        }
        if (duplicated == DuplicationResult.Failed)
            return CaptureGdi();
        if (_scaled != null)
            _scaling!.DrawImage(_captured, 0, 0, _width, _height);
        return "";
    }

    public void Dispose()
    {
        _duplication.Release();
        _scaling?.Dispose();
        _scaled?.Dispose();
        _capturing?.Dispose();
        _captured?.Dispose();
    }
}
