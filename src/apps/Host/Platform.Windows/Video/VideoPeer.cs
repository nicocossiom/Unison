using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
#if NET10_0_OR_GREATER
using unsafe StateCallback = delegate* unmanaged<int, int, nint, void>;
using unsafe KeyCallback = delegate* unmanaged<int, nint, void>;
using unsafe RateCallback = delegate* unmanaged<int, uint, nint, void>;
#endif

namespace Unison.Host;

// libdatachannel 0.25.0 C ABI. Callbacks run on native threads and must never block on the capture loop.

internal sealed unsafe class VideoPeer : IDisposable
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcCreatePeerConnection(byte* c);

#if NET10_0_OR_GREATER
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSetTrackCallback(int pc, StateCallback cb);
#endif

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcAddTrack(int pc, byte* s);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSetLocalDescription(int pc, byte* s);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcGetLocalDescription(int pc, byte* p, int n);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSetRemoteDescription(int pc, byte* s, byte* t);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSetH264Packetizer(int tr, byte* c);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSetH264Depacketizer(int tr, int sep);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcChainRtcpReceivingSession(int tr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcChainRtcpSrReporter(int tr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcChainRtcpNackResponder(int tr, int count);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcChainPliHandler(int tr, KeyCallback cb);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcChainRembHandler(int tr, RateCallback cb);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcRequestKeyframe(int tr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcRequestBitrate(int tr, int rate);

#if NET10_0_OR_GREATER
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSetFrameCallback(int tr, delegate* unmanaged<int, byte*, int, nint, nint, void> cb);
#endif

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSendMessage(int tr, byte* data, int n);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcDeleteTrack(int tr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcDeletePeerConnection(int pc);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern byte rtcIsOpen(int tr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSetTrackRtpTimestamp(int tr, uint ts);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSetGatheringStateChangeCallback(int pc, StateCallback cb);

    [StructLayout(LayoutKind.Sequential)]
    private struct Config
    {
        internal nint Servers;
        internal int Count;
        internal nint Proxy,
            Bind;
        internal int CertificateType;
        internal nint Certificate,
            Key,
            Password;
        internal int Policy;
        internal byte Tcp,
            Mux,
            Manual,
            ForceMedia;
        internal ushort FirstPort,
            LastPort;
        internal int Mtu,
            MaxMessage;
        internal byte DisableVerification;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Packetizer
    {
        internal uint Ssrc;
        internal nint Cname;
        internal byte Payload;
        internal uint Clock;
        internal ushort Sequence;
        internal uint Timestamp;
        internal ushort Fragment;
        internal int Separator,
            Obu;
        internal byte DelayId;
        internal ushort Min,
            Max;
        internal byte ColourId,
            Horz,
            Vert,
            Range,
            Primaries,
            Transfer,
            Matrix;
    }

    private static readonly ConcurrentDictionary<int, VideoPeer> Peers = new();
    private int pc;
    private volatile int track = -1;
    private volatile bool gathered;
    private int key;
    private volatile int rate = 1500000;
    internal int Bitrate => rate;

    internal bool HasKeyRequest => Volatile.Read(ref key) != 0;

    internal bool TakeKeyRequest() => Interlocked.Exchange(ref key, 0) != 0;

    internal bool Open => track >= 0 && rtcIsOpen(track) != 0;
#if NET10_0_OR_GREATER
    internal Action<byte[], uint>? Received;

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("datachannel.dll")]
    static extern int rtcSetMediaInterceptorCallback(int pc, delegate* unmanaged<int, byte*, int, nint, byte*> cb);

    internal delegate void PacketObserver(ReadOnlySpan<byte> packet);
    private PacketObserver? observer;

    internal void ObservePackets(PacketObserver callback)
    {
        observer = callback;
        Ok(rtcSetMediaInterceptorCallback(pc, &Intercept));
    }

    [UnmanagedCallersOnly]
    static byte* Intercept(int connection, byte* data, int length, nint context)
    {
        try
        {
            if (data != null && length >= 12 && Peers.TryGetValue(connection, out var peer))
                peer.observer?.Invoke(new ReadOnlySpan<byte>(data, length));
        }
        catch (Exception)
        { /* Never unwind through native code or discard media on telemetry failure. */ }
        // Pinned libdatachannel 0.25.0 capi.cpp MediaInterceptor::incoming
        // moves non-null returns into a discarded local result vector. Null
        // leaves messages intact. Recheck this on every library upgrade.
        return null;
    }

    [UnmanagedCallersOnly]
    static void Got(int tr, byte* data, int n, nint info, nint p)
    {
        try
        {
            if (n > 0 && n <= 8 * 1024 * 1024 && Peers.TryGetValue(tr, out var peer))
                peer.Received?.Invoke(new ReadOnlySpan<byte>(data, n).ToArray(), info == 0 ? 0 : *(uint*)info);
        }
        catch (Exception)
        { /* An unmanaged callback may not propagate a viewer error. */
        }
    }

    [UnmanagedCallersOnly]
    static void Track(int pc, int tr, nint p)
    {
        if (Peers.TryGetValue(pc, out var peer))
            peer.track = tr;
    }
#endif

#if NETFRAMEWORK
    // Native handlers can run on any RTC thread after registration returns.
    // Keep the delegate instances rooted for the lifetime of the process.
    private delegate void StateCallback(int id, int state, nint context);
    private delegate void KeyCallback(int id, nint context);
    private delegate void RateCallback(int id, uint rate, nint context);
    private static readonly StateCallback Gathering = Gather;
    private static readonly KeyCallback Keyframe = Pli;
    private static readonly RateCallback BitrateChanged = Rate;
#else
    private static readonly StateCallback Gathering = &Gather;
    private static readonly KeyCallback Keyframe = &Pli;
    private static readonly RateCallback BitrateChanged = &Rate;

    [UnmanagedCallersOnly]
#endif
    static void Gather(int pc, int state, nint p)
    {
        if (state == 2 && Peers.TryGetValue(pc, out var peer))
            peer.gathered = true;
    }

#if NET10_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    static void Pli(int tr, nint p)
    {
        if (Peers.TryGetValue(tr, out var peer))
            Interlocked.Exchange(ref peer.key, 1);
    }

#if NET10_0_OR_GREATER
    [UnmanagedCallersOnly]
#endif
    static void Rate(int tr, uint v, nint p)
    {
        if (Peers.TryGetValue(tr, out var peer))
            peer.rate = (int)Math.Max(250000u, Math.Min(v, 4000000u));
    }

#if NETFRAMEWORK
    private static int Ok(int r, [System.Runtime.CompilerServices.CallerMemberName] string? msg = null) =>
#else
    private static int Ok(int r, [System.Runtime.CompilerServices.CallerArgumentExpression("r")] string? msg = null) =>
#endif
        r >= 0 ? r : throw new InvalidOperationException(msg + " " + r);

    private static void Wait(Func<bool> f)
    {
        if (!SpinWait.SpinUntil(f, TimeSpan.FromSeconds(5)))
            throw new TimeoutException("Video negotiation timed out.");
    }

    internal VideoPeer(bool loopback = false)
    {
        Config cfg = new() { Manual = 1 };
        // Optional TURN/STUN URI comes only from the administrator of this machine.
        string? uri = Environment.GetEnvironmentVariable("UNISON_VIDEO_ICE_SERVER");
        fixed (byte* local = "127.0.0.1"u8)
        fixed (byte* address = string.IsNullOrWhiteSpace(uri) ? null : System.Text.Encoding.UTF8.GetBytes(uri + "\0"))
        {
            if (loopback)
                cfg.Bind = (nint)local;
            byte* server = address;
            if (server != null)
            {
                cfg.Servers = (nint)(&server);
                cfg.Count = 1;
            }
            pc = Ok(rtcCreatePeerConnection((byte*)&cfg));
        }
        Peers[pc] = this;
        try
        {
            Ok(rtcSetGatheringStateChangeCallback(pc, Gathering));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private string Local(bool offer)
    {
        fixed (byte* type = offer ? "offer"u8 : "answer"u8)
            Ok(rtcSetLocalDescription(pc, type));
        Wait(() => gathered);
        byte* s = stackalloc byte[32768];
        Ok(rtcGetLocalDescription(pc, s, 32768));
        return new string((sbyte*)s, 0, new ReadOnlySpan<byte>(s, 32768).IndexOf((byte)0), System.Text.Encoding.UTF8);
    }

    private void Remote(string s, bool offer)
    {
        if (s.Length > 32768 || s.IndexOf('\0') >= 0)
            throw new ArgumentException("Invalid video description.");
        fixed (byte* ptr = System.Text.Encoding.UTF8.GetBytes(s + "\0"))
        fixed (byte* type = offer ? "offer"u8 : "answer"u8)
            Ok(rtcSetRemoteDescription(pc, ptr, type));
    }

    internal string Offer(bool desktop = false)
    {
        string level = desktop ? "42e034" : "42e01f";
        var description = System.Text.Encoding.UTF8.GetBytes(
            $"m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:video\r\na=sendonly\r\na=rtcp-mux\r\na=rtpmap:96 H264/90000\r\na=fmtp:96 packetization-mode=1;profile-level-id={level}\r\na=rtcp-fb:96 nack pli\r\na=rtcp-fb:96 goog-remb\r\na=ssrc:1234 cname:application\r\n\0"
        );
        fixed (byte* desc = description)
            track = Ok(rtcAddTrack(pc, desc));
        Peers[track] = this;
        fixed (byte* name = "application"u8)
        {
            Packetizer packet = new()
            {
                Ssrc = 1234,
                Cname = (nint)name,
                Payload = 96,
                Clock = 90000,
                // Leave room for RTP, SRTP and TURN on 1280-byte VPN paths.
                Fragment = 1100,
                Separator = 3,
            };
            Ok(rtcSetH264Packetizer(track, (byte*)&packet));
        }
        Ok(rtcChainRtcpSrReporter(track));
        Ok(rtcChainRtcpNackResponder(track, 256));
        Ok(rtcChainPliHandler(track, Keyframe));
        Ok(rtcChainRembHandler(track, BitrateChanged));
        return Local(true);
    }

#if NET10_0_OR_GREATER
    internal string Answer(string offer)
    {
        Ok(rtcSetTrackCallback(pc, &Track));
        Remote(offer, true);
        Wait(() => track >= 0);
        Peers[track] = this;
        Ok(rtcSetH264Depacketizer(track, 1));
        Ok(rtcChainRtcpReceivingSession(track));
        Ok(rtcSetFrameCallback(track, &Got));
        return Local(false);
    }
#endif

    internal void Connect(string answer) => Remote(answer, false);

    internal void RequestKeyframe() => Ok(rtcRequestKeyframe(track));

    internal void RequestBitrate(int rate) => Ok(rtcRequestBitrate(track, rate));

    internal void Send(byte[] data, int length, uint timestamp)
    {
        Ok(rtcSetTrackRtpTimestamp(track, timestamp));
        fixed (byte* ptr = data)
            Ok(rtcSendMessage(track, ptr, length));
    }

    public void Dispose()
    {
        int connection = Interlocked.Exchange(ref pc, -1);
        if (connection < 0)
            return;
        Peers.TryRemove(connection, out _);
        if (track >= 0)
        {
            Peers.TryRemove(track, out _);
            rtcDeleteTrack(track);
        }
        rtcDeletePeerConnection(connection);
    }
}
