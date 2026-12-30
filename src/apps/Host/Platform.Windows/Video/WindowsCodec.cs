using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;

namespace Unison.Host;

internal sealed unsafe partial class WindowsCodec : IDisposable
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int OpenAdapterCodec(int w, int h, int fps, int rate, uint adapter, out nint codec);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int ResetCodec(nint codec, int w, int h, int fps, int rate);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int CloseCodec(nint codec);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int ProcessCodec(
        nint codec,
        byte* input,
        int length,
        long ticks,
        int rate,
        int key,
        byte* output,
        int capacity,
        out int size,
        out long time
    );

    private const int PrewarmWidth = 1280;
    private const int PrewarmHeight = 720;
    private const int PrewarmFps = 12;
    private const int PrewarmRate = 2_000_000;
    internal static TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private sealed class PooledEncoder : IDisposable
    {
        internal readonly uint Adapter;
        internal nint Codec;
#if NET10_0_OR_GREATER
        internal EncoderProcess? Worker;
#endif
        internal PooledEncoder(uint adapter, nint codec
#if NET10_0_OR_GREATER
            , EncoderProcess? worker = null
#endif
        )
        {
            Adapter = adapter;
            Codec = codec;
#if NET10_0_OR_GREATER
            Worker = worker;
#endif
        }

        internal bool TryReset(int width, int height, int fps, int rate)
        {
#if NET10_0_OR_GREATER
            if (Worker != null)
                return Worker.TryReset(width, height, fps, rate);
#endif
            return Codec != 0 && ResetCodec(Codec, width, height, fps, rate) >= 0;
        }

        public void Dispose()
        {
#if NET10_0_OR_GREATER
            Worker?.Dispose();
            Worker = null;
#endif
            if (Codec != 0)
            {
                CloseCodec(Codec);
                Codec = 0;
            }
        }
    }

    private static readonly object poolLock = new();
    private static PooledEncoder? idle;
    private static Timer? idleTimer;
    private static Task? prewarming;
    private static uint prewarmingAdapter;
    private static int poolGeneration;

    static WindowsCodec()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ReleaseIdle();
    }

    internal static void ReleaseIdle()
    {
        PooledEncoder? toDispose;
        lock (poolLock)
        {
            poolGeneration++;
            toDispose = idle;
            idle = null;
            idleTimer?.Dispose();
            idleTimer = null;
        }
        toDispose?.Dispose();
    }

    internal static bool HasIdle
    {
        get
        {
            lock (poolLock)
                return idle != null;
        }
    }

    internal static void Prewarm()
    {
        if (!Environment.Is64BitProcess || !File.Exists(Path.Combine(AppContext.BaseDirectory, "UnisonVideo.dll")))
            return;
        uint adapter;
#if NET10_0_OR_GREATER
        try { adapter = ParseAdapter(Adapter); }
        catch { return; }
#else
        if (preferSoftware)
            return;
        adapter = 0;
#endif
        int generation;
        lock (poolLock)
        {
            if (idle != null && idle.Adapter == adapter)
                return;
            if (prewarming != null && !prewarming.IsCompleted && prewarmingAdapter == adapter)
                return;
            generation = poolGeneration;
            prewarmingAdapter = adapter;
            prewarming = Task.Run(() => CreateForPool(adapter, generation));
        }
    }

    private static void CreateForPool(uint adapter, int generation)
    {
        PooledEncoder? created = null;
        try
        {
#if NET10_0_OR_GREATER
            if ((adapter >> 16) == 0x10de)
                created = new PooledEncoder(adapter, 0, new EncoderProcess(PrewarmWidth, PrewarmHeight, PrewarmFps, PrewarmRate, adapter));
            else
#endif
            {
                int hr = OpenAdapterCodec(PrewarmWidth, PrewarmHeight, PrewarmFps, PrewarmRate, adapter, out nint handle);
                if (hr < 0)
                    return;
                created = new PooledEncoder(adapter, handle);
            }
            lock (poolLock)
            {
                if (generation != poolGeneration || idle != null)
                    return;
                idle = created;
                ResetIdleTimerLocked();
                created = null;
            }
        }
        catch
        {
            // Optional warm-up; live open will report any real encoder error.
        }
        finally
        {
            created?.Dispose();
        }
    }

    private static void ResetIdleTimerLocked()
    {
        idleTimer?.Dispose();
        idleTimer = null;
        if (idle == null)
            return;
        int ms = (int)Math.Max(1, Math.Min(int.MaxValue, IdleTimeout.TotalMilliseconds));
        // Disposing a timer does not cancel a callback that was already queued.
        int gen = ++poolGeneration;
        idleTimer = new Timer(_ =>
        {
            PooledEncoder? expired = null;
            lock (poolLock)
            {
                if (gen == poolGeneration && idle != null)
                {
                    expired = idle;
                    idle = null;
                    idleTimer?.Dispose();
                    idleTimer = null;
                }
            }
            expired?.Dispose();
        }, null, ms, Timeout.Infinite);
    }

    private static PooledEncoder? TakePooled(uint adapter)
    {
        PooledEncoder? obsolete = null;
        Task? pending = null;
        lock (poolLock)
        {
            if (idle != null)
            {
                var found = idle;
                idle = null;
                idleTimer?.Dispose();
                idleTimer = null;
                if (found.Adapter == adapter)
                    return found;
                obsolete = found;
            }
            if (prewarming != null && !prewarming.IsCompleted && prewarmingAdapter == adapter)
                pending = prewarming;
        }
        obsolete?.Dispose();
        if (pending != null)
        {
            // Join an in-flight prewarm instead of launching a duplicate hardware activation.
            pending.Wait(TimeSpan.FromSeconds(5));
            lock (poolLock)
            {
                if (idle != null && idle.Adapter == adapter)
                {
                    var found = idle;
                    idle = null;
                    idleTimer?.Dispose();
                    idleTimer = null;
                    return found;
                }
            }
        }
        return null;
    }

    private static void ReturnToPool(PooledEncoder encoder)
    {
        PooledEncoder? excess = null;
        lock (poolLock)
        {
            uint currentAdapter = 0;
#if NET10_0_OR_GREATER
            try { currentAdapter = ParseAdapter(Adapter); }
            catch { currentAdapter = uint.MaxValue; }
#endif
            if (idle == null && encoder.Adapter == currentAdapter)
            {
                idle = encoder;
                ResetIdleTimerLocked();
            }
            else
            {
                excess = encoder;
            }
        }
        excess?.Dispose();
    }

#if NET10_0_OR_GREATER
    private static string? adapterSetting;
    internal static string? Adapter
    {
        get => adapterSetting;
        set
        {
            if (!string.Equals(adapterSetting, value, StringComparison.OrdinalIgnoreCase))
            {
                adapterSetting = value;
                ReleaseIdle();
            }
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int VideoAdapter(uint index, out uint id, char* name, int capacity);

    internal static System.Collections.Generic.Dictionary<string, string> Adapters()
    {
        var choices = new System.Collections.Generic.Dictionary<string, string> { ["auto"] = "Automatic" };
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "UnisonVideo.dll")))
            return choices;
        char* name = stackalloc char[128];
        for (uint index = 0; ; index++)
        {
            int hr = VideoAdapter(index, out uint id, name, 128);
            if (hr == 1)
                break;
            Marshal.ThrowExceptionForHR(hr);
            if (id == 0)
                continue;
            string key = $"{id >> 16:x4}:{id & 65535:x4}";
            choices[key] = choices.ContainsKey(key) ? "" : new string(name);
        }
        return choices;
    }

    internal static uint ParseAdapter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (value.Length == 9 && value[4] == ':'
            && ushort.TryParse(value.AsSpan(0, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var vendor)
            && ushort.TryParse(value.AsSpan(5), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var device)
            && vendor != 0)
            return ((uint)vendor << 16) | device;
        throw new ArgumentException("GPU selection must be auto or a hexadecimal PCI vendor:device pair.");
    }

    private EncoderProcess? worker;
#else
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int OpenSoftwareCodec(int w, int h, int fps, int rate, out nint codec);

    private static bool preferSoftware;

    // Check first-frame output and keyframe recovery before advertising either path.
    internal static bool Probe()
    {
        if (!Environment.Is64BitProcess || !File.Exists(Path.Combine(AppContext.BaseDirectory, "UnisonVideo.dll")))
            return false;
        if (ProbeEncoder(false))
            return true;
        preferSoftware = ProbeEncoder(true);
        return preferSoftware;
    }

    private static bool ProbeEncoder(bool software)
    {
        try
        {
            const int width = 640, height = 480, fps = 15, rate = 1000000;
            using var encoder = new WindowsCodec(fps, rate, width, height, software);
            var input = new byte[width * height * 3 / 2];
            using var stream = new MemoryStream();
            var mp4 = new FragmentedMp4(stream, width, height, fps);
            int size = encoder.Process(input, 0, rate);
            mp4.Append(encoder.Output.AsSpan(0, size).ToArray(), 0, DateTime.UtcNow.Ticks);
            size = encoder.Process(input, TimeSpan.TicksPerSecond, rate, true);
            if (!FragmentedMp4.IsKey(encoder.Output.AsSpan(0, size).ToArray()))
                throw new InvalidDataException("Encoder did not return a requested keyframe.");
            return true;
        }
        catch (Exception ex)
        {
            HostLog.Write($"{(software ? "Software" : "Hardware")} H.264 probe failed: {ex.Message}");
            return false;
        }
    }
#endif

    private nint codec;
    private readonly uint adapterId;
    private readonly bool hardware;
    private bool faulted;
    internal readonly byte[] Output;

    internal WindowsCodec(int fps, int rate, int width, int height)
#if NETFRAMEWORK
        : this(fps, rate, width, height, null) { }

    // Probes exercise one encoder at a time. Real recordings can also fall back
    // if the hardware session limit is reached or the requested size is unsupported.
    private WindowsCodec(int fps, int rate, int width, int height, bool? software)
    {
        adapterId = 0;
        Output = new byte[checked(width * height * 2)];
        if (!(software ?? preferSoftware))
        {
            if (TakePooled(0) is { } pooled)
            {
                if (pooled.TryReset(width, height, fps, rate))
                {
                    codec = pooled.Codec;
                    pooled.Codec = 0;
                    hardware = true;
                    return;
                }
                pooled.Dispose();
            }
            int hr = OpenAdapterCodec(width, height, fps, rate, 0, out codec);
            if (hr >= 0)
            {
                hardware = true;
                return;
            }
            if (software == false)
                Marshal.ThrowExceptionForHR(hr);
        }
        Marshal.ThrowExceptionForHR(OpenSoftwareCodec(width, height, fps, rate, out codec));
        HostLog.Write("Using Windows software H.264 encoding.");
    }
#else
    {
        Output = new byte[checked(width * height * 2)];
        adapterId = ParseAdapter(Adapter);
        hardware = true;
        if (TakePooled(adapterId) is { } pooled)
        {
            if (pooled.TryReset(width, height, fps, rate))
            {
                worker = pooled.Worker;
                pooled.Worker = null;
                codec = pooled.Codec;
                pooled.Codec = 0;
                return;
            }
            pooled.Dispose();
        }
        if ((adapterId >> 16) == 0x10de)
        {
            worker = new EncoderProcess(width, height, fps, rate, adapterId);
            return;
        }
        Marshal.ThrowExceptionForHR(OpenAdapterCodec(width, height, fps, rate, adapterId, out codec));
    }
#endif

    internal int Process(byte[] input, long ticks, int rate = 0, bool key = false)
    {
        try
        {
#if NET10_0_OR_GREATER
            if (worker != null)
                return worker.ProcessFrame(input, ticks, rate, key, Output);
#endif
            fixed (
                byte* src = input,
                    dest = Output
            )
            {
                Marshal.ThrowExceptionForHR(
                    ProcessCodec(codec, src, input.Length, ticks, rate, key ? 1 : 0, dest, Output.Length, out int size, out _)
                );
                return size;
            }
        }
        catch
        {
            faulted = true;
            throw;
        }
    }

    public void Dispose()
    {
#if NET10_0_OR_GREATER
        if (!faulted && hardware && (worker != null || codec != 0))
        {
            var pooled = new PooledEncoder(adapterId, codec, worker);
            worker = null;
            codec = 0;
            ReturnToPool(pooled);
            return;
        }
        worker?.Dispose();
        worker = null;
#else
        if (!faulted && hardware && codec != 0)
        {
            var pooled = new PooledEncoder(adapterId, codec);
            codec = 0;
            ReturnToPool(pooled);
            return;
        }
#endif
        if (codec != 0)
            CloseCodec(codec);
        codec = 0;
    }
}
