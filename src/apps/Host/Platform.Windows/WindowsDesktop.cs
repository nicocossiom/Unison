using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

internal sealed class WindowsDesktop : IDesktop, IVideoPlatform
{
    public IAppCapture CreateCapture(int processId) => new WindowsAppCapture(processId);

#if NETFRAMEWORK
    private static readonly Lazy<bool> available = new(WindowsCodec.Probe);
#endif

    public bool SupportsVideo
    {
        get
        {
#if NET10_0_OR_GREATER
            return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64
                && File.Exists(Path.Combine(Environment.SystemDirectory, "mfplat.dll"))
                && File.Exists(Path.Combine(AppContext.BaseDirectory, "UnisonVideo.dll"));
#else
            return available.Value;
#endif
        }
    }

    public IVideoFile CreateRecording(string path, int fps, int bitrate, int width, int height, RecordingQueue? queue)
    {
        if (!SupportsVideo)
            throw new PlatformNotSupportedException("MP4 recording requires a compatible H.264 encoder.");
        return new Mp4Recording(path, queue, fps, bitrate, width, height);
    }

    public void PrewarmVideo()
    {
        if (SupportsVideo)
            WindowsCodec.Prewarm();
    }

    public void ReleaseIdleVideo() => WindowsCodec.ReleaseIdle();

    public IReadOnlyList<string> Screens =>
        [.. Screen.AllScreens.OrderByDescending(s => s.Primary).Select(s => $"{s.Bounds.Width}×{s.Bounds.Height}")];

    // Monitor indices put the primary display first and preserve the order of the others.
    // Avoid sorting and allocating a second array on every cursor or capture tick.
    internal static Rectangle MonitorBounds(Screen[] screens, int monitor)
    {
        int index = Math.Max(0, Math.Min(screens.Length - 1, monitor));
        for (int i = 0; i < screens.Length; i++)
        {
            if (screens[i].Primary)
                return screens[index == 0 ? i : index <= i ? index - 1 : index].Bounds;
        }
        return screens[index].Bounds;
    }

    public bool Controlled => HostControl.Holder is not null;

    public async Task WatchAsync(Stream stream, CancellationToken cancellation)
    {
        HostPresence.ViewerJoined();
        try
        {
            await new ScreenStreamer(stream).RunAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            HostPresence.ViewerLeft();
        }
    }

    public Task ControlAsync(Stream stream, CancellationToken cancellation) => new ControlConnection(stream).RunAsync(cancellation);
    public DebuggerInfo StartDebugger() => RemoteDebugger.Start();

    public Task<byte[]> ScreenshotAsync()
    {
        Rectangle desktop = SystemInformation.VirtualScreen;
        using Bitmap bitmap = new(desktop.Width, desktop.Height);
        using (Graphics graphics = Graphics.FromImage(bitmap))
            graphics.CopyFromScreen(desktop.Location, Point.Empty, desktop.Size);
        using MemoryStream png = new();
        bitmap.Save(png, ImageFormat.Png);
        return Task.FromResult(png.ToArray());
    }
}
