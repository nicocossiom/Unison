using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace Unison.Host;

/// <summary>What asking a monitor's duplication for its pixels gave.</summary>
internal enum DuplicationResult
{
    /// <summary>New pixels were copied.</summary>
    Updated,

    /// <summary>Nothing changed since the caller last copied.</summary>
    Same,

    /// <summary>It cannot give pixels now (a secure desktop, a mode change): capture some other way.</summary>
    Failed,
}

/// <summary>
/// Windows' Desktop Duplication of one monitor, shared by everyone capturing it, since a process can duplicate an output
/// only once. It wakes as soon as the desktop changes and costs nothing while it does not.
/// </summary>
internal sealed unsafe class MonitorDuplication
{
    private const int WaitTimeout = unchecked((int)0x887A0027);
    private const int AccessLost = unchecked((int)0x887A0026);
    private const int MaxCachedScalers = 6;
    private const uint FormatBgra = 87;
    private const uint UsageDefault = 0;
    private const uint UsageStaging = 3;
    private const uint BindShaderResource = 0x8;
    private const uint BindRenderTarget = 0x20;
    private const uint CpuRead = 0x20000;
    private const uint CreateBgraSupport = 0x20;
    private const uint CreateVideoSupport = 0x800;
    private const uint SdkVersion = 7;
    private const int RotationIdentity = 1;

    private static readonly Dictionary<Rectangle, MonitorDuplication> All = [];
    private static Guid _factoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static Guid _output1Id = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static Guid _textureId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private readonly Rectangle _bounds;
    private int _users;
    private long _version;
    private long _cachedVersion;

    // DXGI timestamps use the same performance counter as Stopwatch.
    internal long LastPresentTime { get; private set; }
    internal long LastAcquiredTimestamp { get; private set; }
    internal long LastReadbackTicks { get; private set; }
    internal uint AccumulatedFrames { get; private set; }
    internal int LastError { get; private set; }
    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _duplication;
    private IntPtr _frame;
    private IntPtr _staging;
    private IntPtr _pixelStaging;
#if NET10_0_OR_GREATER
    private readonly Dictionary<(int Width, int Height), IntPtr> _scalers = [];
    private bool _scalerUnavailable;
#endif

    private MonitorDuplication(Rectangle bounds) => _bounds = bounds;

    /// <summary>The duplication of the monitor with these bounds, for a user who gives it back with <see cref="Release"/>.</summary>
    public static MonitorDuplication For(Rectangle bounds)
    {
        lock (All)
        {
            if (!All.TryGetValue(bounds, out MonitorDuplication? found))
                All[bounds] = found = new MonitorDuplication(bounds);
            found._users++;
            return found;
        }
    }

    /// <summary>Gives it back; the last user closes it.</summary>
    public void Release()
    {
        lock (All)
        {
            if (--_users > 0)
                return;
            // DuplicateOutput permits only one instance per process and output.
            // Finish releasing it before another viewer acquires this monitor.
            lock (this)
                Close();
            All.Remove(_bounds);
        }
    }

    /// <summary>
    /// Acquires the latest desktop image into <see cref="_frame"/>, skipping pointer-only updates while
    /// <paramref name="waitMs"/> remains.
    /// </summary>
    private DuplicationResult AcquireLocked(ref long seen, int waitMs, bool needInitial = true)
    {
        if (_duplication == IntPtr.Zero && !Open())
            return DuplicationResult.Failed;
        long start = Stopwatch.GetTimestamp();
        long deadline = waitMs > 0 ? start + (waitMs * Stopwatch.Frequency / 1000) : start;
        byte* info = stackalloc byte[64];
        bool retried = false;
        while (true)
        {
            int remaining = waitMs <= 0 ? 0 : (int)Math.Max(0, (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
            IntPtr resource = IntPtr.Zero;
            int result = ((delegate* unmanaged[Stdcall]<IntPtr, uint, byte*, IntPtr*, int>)Slot(_duplication, 8))(
                _duplication,
                (uint)remaining,
                info,
                &resource
            );
            if (result >= 0)
            {
                LastError = 0;
                // A frame with no present time only moved the pointer, or is an empty initial surface right after DuplicateOutput.
                long presentTime = *(long*)info;
                bool image = presentTime != 0 || (_version == 0 && (waitMs <= 0 || Stopwatch.GetTimestamp() >= deadline));
                if (image)
                {
                    IntPtr texture = IntPtr.Zero;
                    fixed (Guid* id = &_textureId)
                        result = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(resource, 0))(resource, id, &texture);
                    if (result >= 0 && EnsureFrameLocked())
                    {
                        LastAcquiredTimestamp = Stopwatch.GetTimestamp();
                        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Slot(_context, 47))(_context, _frame, texture);
                        Free(ref texture);
                        LastPresentTime = presentTime;
                        AccumulatedFrames = *(uint*)(info + 16);
                        _cachedVersion = ++_version;
                    }
                    else
                    {
                        Free(ref texture);
                        if (result >= 0)
                            result = unchecked((int)0x8007000E);
                    }
                }
                Free(ref resource);
                ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(_duplication, 14))(_duplication);
                if (result < 0)
                {
                    LastError = result;
                    Close();
                    return DuplicationResult.Failed;
                }
                if (image)
                    break;
                // Pointer-only or empty initial frame: keep waiting for a real image update if budget remains.
                if ((_version > 0 && seen != _version) || waitMs <= 0 || Stopwatch.GetTimestamp() >= deadline)
                    break;
                continue;
            }
            if (result == WaitTimeout)
            {
                LastError = 0;
                break;
            }
            if (result == AccessLost && !retried)
            {
                retried = true;
                Close();
                if (Open())
                    continue;
                return DuplicationResult.Failed;
            }
            // The desktop changed hands (a secure prompt, a mode change): opened again on the next call.
            LastError = result;
            Close();
            return DuplicationResult.Failed;
        }
        // A single viewer may have consumed the last texture directly, without
        // populating the shared frame. Never pass a missing or stale frame to D3D.
        if (_cachedVersion == 0 || _cachedVersion != _version)
            return needInitial ? DuplicationResult.Failed : DuplicationResult.Same;
        return seen == _version ? DuplicationResult.Same : DuplicationResult.Updated;
    }

#if NET10_0_OR_GREATER
    /// <summary>
    /// Samples 1–4 BGRA pixels from the duplicated monitor via a tiny staging texture instead of copying the full desktop.
    /// Treats <see cref="WaitTimeout"/> as <see cref="DuplicationResult.Same"/> even before the first present.
    /// </summary>
    internal DuplicationResult SamplePixels(ReadOnlySpan<Point> points, Span<uint> bgra, ref long seen, int waitMs, bool acceptInitial = false)
    {
        if (points.Length is < 1 or > 4 || bgra.Length < points.Length)
            throw new ArgumentOutOfRangeException(nameof(points));
        for (int i = 0; i < points.Length; i++)
        {
            if (points[i].X < 0 || points[i].X >= _bounds.Width || points[i].Y < 0 || points[i].Y >= _bounds.Height)
                throw new ArgumentOutOfRangeException(nameof(points), "Sample point lies outside monitor bounds.");
        }
        lock (this)
        {
            if (_duplication == IntPtr.Zero && !Open())
                return DuplicationResult.Failed;
            if (!EnsurePixelStagingLocked())
            {
                Close();
                return DuplicationResult.Failed;
            }
            if (_users > 1)
            {
                DuplicationResult status = AcquireLocked(ref seen, waitMs, needInitial: false);
                if (status != DuplicationResult.Updated)
                    return status;
                long tRead = Stopwatch.GetTimestamp();
                if (!EnsurePixelStagingLocked() || !ReadPixelsFromTextureLocked(_frame, points, bgra))
                {
                    Close();
                    return DuplicationResult.Failed;
                }
                LastReadbackTicks = Stopwatch.GetTimestamp() - tRead;
                seen = _version;
                return DuplicationResult.Updated;
            }

            long start = Stopwatch.GetTimestamp();
            long deadline = waitMs > 0 ? start + (waitMs * Stopwatch.Frequency / 1000) : start;
            byte* info = stackalloc byte[64];
            bool retried = false;
            while (true)
            {
                int remaining = waitMs <= 0 ? 0 : (int)Math.Max(0, (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
                IntPtr resource = IntPtr.Zero;
                int result = ((delegate* unmanaged[Stdcall]<IntPtr, uint, byte*, IntPtr*, int>)Slot(_duplication, 8))(
                    _duplication,
                    (uint)remaining,
                    info,
                    &resource
                );
                if (result >= 0)
                {
                    LastError = 0;
                    long presentTime = *(long*)info;
                    bool image = presentTime != 0 || (acceptInitial && _version == 0);
                    bool readOk = true;
                    if (image)
                    {
                        IntPtr texture = IntPtr.Zero;
                        fixed (Guid* id = &_textureId)
                            result = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(resource, 0))(resource, id, &texture);
                        if (result >= 0)
                        {
                            long tRead = Stopwatch.GetTimestamp();
                            LastAcquiredTimestamp = tRead;
                            readOk = ReadPixelsFromTextureLocked(texture, points, bgra);
                            LastReadbackTicks = Stopwatch.GetTimestamp() - tRead;
                            if (readOk)
                            {
                                LastPresentTime = presentTime;
                                AccumulatedFrames = *(uint*)(info + 16);
                                _version++;
                            }
                            Free(ref texture);
                        }
                    }
                    Free(ref resource);
                    ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(_duplication, 14))(_duplication);
                    if (result < 0 || !readOk)
                    {
                        if (result < 0)
                            LastError = result;
                        Close();
                        return DuplicationResult.Failed;
                    }
                    if (image)
                    {
                        seen = _version;
                        return DuplicationResult.Updated;
                    }
                    if (waitMs <= 0 || Stopwatch.GetTimestamp() >= deadline)
                        return DuplicationResult.Same;
                    continue;
                }
                if (result == WaitTimeout)
                {
                    LastError = 0;
                    return DuplicationResult.Same;
                }
                if (result == AccessLost && !retried)
                {
                    retried = true;
                    Close();
                    if (Open() && EnsurePixelStagingLocked())
                        continue;
                    return DuplicationResult.Failed;
                }
                LastError = result;
                Close();
                return DuplicationResult.Failed;
            }
        }
    }

    private bool ReadPixelsFromTextureLocked(IntPtr sourceTexture, ReadOnlySpan<Point> points, Span<uint> bgra)
    {
        uint* box = stackalloc uint[6];
        for (int i = 0; i < points.Length; i++)
        {
            box[0] = (uint)points[i].X;
            box[1] = (uint)points[i].Y;
            box[2] = 0;
            box[3] = (uint)(points[i].X + 1);
            box[4] = (uint)(points[i].Y + 1);
            box[5] = 1;
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, uint*, void>)Slot(_context, 46))(
                _context,
                _pixelStaging,
                0,
                (uint)i,
                0,
                0,
                sourceTexture,
                0,
                box
            );
        }
        byte* mapped = stackalloc byte[16 + sizeof(IntPtr)];
        int result = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, byte*, int>)Slot(_context, 14))(
            _context,
            _pixelStaging,
            0,
            1,
            0,
            mapped
        );
        if (result < 0)
        {
            LastError = result;
            return false;
        }
        uint* pixels = *(uint**)mapped;
        for (int i = 0; i < points.Length; i++)
            bgra[i] = pixels[i];
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Slot(_context, 15))(_context, _pixelStaging, 0);
        return true;
    }

    private bool EnsurePixelStagingLocked()
    {
        if (_pixelStaging != IntPtr.Zero)
            return true;
        uint* texture = stackalloc uint[11];
        texture[0] = 4;
        texture[1] = 1;
        texture[2] = 1;
        texture[3] = 1;
        texture[4] = FormatBgra;
        texture[5] = 1;
        texture[6] = 0;
        texture[7] = UsageStaging;
        texture[8] = 0;
        texture[9] = CpuRead;
        texture[10] = 0;
        IntPtr staging = IntPtr.Zero;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint*, IntPtr, IntPtr*, int>)Slot(_device, 5))(_device, texture, IntPtr.Zero, &staging);
        if (hr < 0)
        {
            LastError = hr;
            return false;
        }
        _pixelStaging = staging;
        return true;
    }
#endif

    /// <summary>
    /// Copies the monitor's pixels (32 bits, top row first) when they are newer than <paramref name="seen"/>, waiting up to
    /// <paramref name="waitMs"/> for a change.
    /// </summary>
    public DuplicationResult Copy(IntPtr target, int stride, ref long seen, int waitMs)
    {
        lock (this)
        {
            DuplicationResult status = AcquireLocked(ref seen, waitMs);
            if (status != DuplicationResult.Updated)
                return status;
            if (_staging == IntPtr.Zero && !CreateStaging())
            {
                Close();
                return DuplicationResult.Failed;
            }
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Slot(_context, 47))(_context, _staging, _frame);
            byte* mapped = stackalloc byte[16 + sizeof(IntPtr)];
            int result = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, byte*, int>)Slot(_context, 14))(
                _context,
                _staging,
                0,
                1,
                0,
                mapped
            );
            if (result < 0)
            {
                Close();
                return DuplicationResult.Failed;
            }
            byte* source = *(byte**)mapped;
            int pitch = *(int*)(mapped + sizeof(IntPtr));
            int row = _bounds.Width * 4;
            for (int y = 0; y < _bounds.Height; y++)
                Buffer.MemoryCopy(source + (y * pitch), (byte*)target + (y * stride), row, row);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Slot(_context, 15))(_context, _staging, 0);
            seen = _version;
            return DuplicationResult.Updated;
        }
    }

#if NET10_0_OR_GREATER
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll")]
    private static extern int OpenScaler(IntPtr device, IntPtr context, int srcW, int srcH, int dstW, int dstH, out IntPtr scaler);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll")]
    private static extern int DispatchScaler(IntPtr scaler, IntPtr source, int transientInput);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll")]
    private static extern int ReadbackScaler(IntPtr scaler, byte* dest, int capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll")]
    private static extern int ScaleToNv12(IntPtr scaler, IntPtr source, byte* dest, int capacity, int transientInput);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("UnisonVideo.dll")]
    private static extern int CloseScaler(IntPtr scaler);

    /// <summary>
    /// Scales and converts the duplicated desktop texture to NV12 on the GPU. Returns <c>null</c> when the
    /// hardware scaler is unavailable so the caller can fall back to CPU scaling.
    /// </summary>
    public DuplicationResult? TryCopyNv12(byte[] target, int width, int height, ref long seen, int waitMs, bool needInitial = false)
    {
        lock (this)
        {
            if (_scalerUnavailable)
                return null;
            if (_duplication == IntPtr.Zero && !Open())
                return DuplicationResult.Failed;
            // Fast path for a single viewer: run the compute shader directly on the DXGI desktop texture
            // before ReleaseFrame() to avoid copying the full-resolution desktop buffer on the GPU.
            if (_users == 1)
            {
                if (!TryGetScalerLocked(width, height, out IntPtr directScaler))
                    return null;
                return AcquireDirectNv12Locked(directScaler, width, height, target, ref seen, waitMs, needInitial);
            }
            DuplicationResult status = AcquireLocked(ref seen, waitMs, needInitial || _version == 0);
            if (status != DuplicationResult.Updated)
                return status;
            // Access loss during acquisition can recreate the device and free every scaler.
            if (!TryGetScalerLocked(width, height, out IntPtr scaler))
                return null;
            int hr;
            fixed (byte* dest = target)
                hr = ScaleToNv12(scaler, _frame, dest, target.Length, 0);
            if (hr < 0)
            {
                _scalerUnavailable = true;
                ReleaseScalersLocked();
                return null;
            }
            seen = _version;
            return DuplicationResult.Updated;
        }
    }

    private DuplicationResult? AcquireDirectNv12Locked(IntPtr scaler, int width, int height, byte[] target, ref long seen, int waitMs, bool needInitial)
    {
        long start = Stopwatch.GetTimestamp();
        long deadline = waitMs > 0 ? start + (waitMs * Stopwatch.Frequency / 1000) : start;
        byte* info = stackalloc byte[64];
        bool retried = false;
        while (true)
        {
            int remaining = waitMs <= 0 ? 0 : (int)Math.Max(0, (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
            IntPtr resource = IntPtr.Zero;
            int result = ((delegate* unmanaged[Stdcall]<IntPtr, uint, byte*, IntPtr*, int>)Slot(_duplication, 8))(
                _duplication,
                (uint)remaining,
                info,
                &resource
            );
            if (result >= 0)
            {
                LastError = 0;
                long presentTime = *(long*)info;
                bool image = presentTime != 0 || (_version == 0 && (waitMs <= 0 || Stopwatch.GetTimestamp() >= deadline));
                int scaleHr = 0;
                if (image)
                {
                    IntPtr texture = IntPtr.Zero;
                    fixed (Guid* id = &_textureId)
                        result = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(resource, 0))(resource, id, &texture);
                    if (result >= 0)
                    {
                        LastAcquiredTimestamp = Stopwatch.GetTimestamp();
                        scaleHr = DispatchScaler(scaler, texture, 1);
                        if (scaleHr >= 0)
                        {
                            LastPresentTime = presentTime;
                            AccumulatedFrames = *(uint*)(info + 16);
                            _version++;
                        }
                        else if (EnsureFrameLocked())
                        {
                            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Slot(_context, 47))(_context, _frame, texture);
                            LastPresentTime = presentTime;
                            AccumulatedFrames = *(uint*)(info + 16);
                            _cachedVersion = ++_version;
                        }
                        Free(ref texture);
                    }
                }
                Free(ref resource);
                ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(_duplication, 14))(_duplication);
                if (result < 0)
                {
                    LastError = result;
                    Close();
                    return DuplicationResult.Failed;
                }
                if (image && scaleHr >= 0)
                {
                    fixed (byte* dest = target)
                        scaleHr = ReadbackScaler(scaler, dest, target.Length);
                }
                if (scaleHr < 0)
                {
                    _scalerUnavailable = true;
                    ReleaseScalersLocked();
                    return null;
                }
                if (image)
                {
                    seen = _version;
                    return DuplicationResult.Updated;
                }
                if (waitMs <= 0 || Stopwatch.GetTimestamp() >= deadline)
                    break;
                continue;
            }
            if (result == WaitTimeout)
            {
                LastError = 0;
                break;
            }
            if (result == AccessLost && !retried)
            {
                retried = true;
                Close();
                if (Open() && TryGetScalerLocked(width, height, out scaler))
                    continue;
                return _scalerUnavailable ? null : DuplicationResult.Failed;
            }
            LastError = result;
            Close();
            return DuplicationResult.Failed;
        }
        if (_version == 0 || needInitial)
            return DuplicationResult.Failed;
        return DuplicationResult.Same;
    }

    private bool TryGetScalerLocked(int width, int height, out IntPtr scaler)
    {
        var key = (width, height);
        if (_scalers.TryGetValue(key, out scaler))
            return true;
        if (_scalers.Count >= MaxCachedScalers)
            ReleaseScalersLocked();
        try
        {
            if (OpenScaler(_device, _context, _bounds.Width, _bounds.Height, width, height, out scaler) < 0)
            {
                _scalerUnavailable = true;
                scaler = IntPtr.Zero;
                return false;
            }
            _scalers[key] = scaler;
            return true;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            _scalerUnavailable = true;
            scaler = IntPtr.Zero;
            return false;
        }
    }

    private void ReleaseScalersLocked()
    {
        foreach (IntPtr scaler in _scalers.Values)
            CloseScaler(scaler);
        _scalers.Clear();
    }
#endif

    private bool EnsureFrameLocked()
    {
        if (_frame != IntPtr.Zero)
            return true;
        uint* texture = stackalloc uint[11];
        texture[0] = (uint)_bounds.Width;
        texture[1] = (uint)_bounds.Height;
        texture[2] = 1;
        texture[3] = 1;
        texture[4] = FormatBgra;
        texture[5] = 1;
        texture[6] = 0;
        texture[7] = UsageDefault;
        texture[8] = BindShaderResource | BindRenderTarget;
        texture[9] = 0;
        texture[10] = 0;
        IntPtr frame = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, IntPtr, IntPtr*, int>)Slot(_device, 5))(_device, texture, IntPtr.Zero, &frame) < 0)
            return false;
        _frame = frame;
        return true;
    }

    private bool CreateStaging()
    {
        uint* texture = stackalloc uint[11];
        texture[0] = (uint)_bounds.Width;
        texture[1] = (uint)_bounds.Height;
        texture[2] = 1;
        texture[3] = 1;
        texture[4] = FormatBgra;
        texture[5] = 1;
        texture[6] = 0;
        texture[7] = UsageStaging;
        texture[8] = 0;
        texture[9] = CpuRead;
        texture[10] = 0;
        IntPtr staging = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, IntPtr, IntPtr*, int>)Slot(_device, 5))(_device, texture, IntPtr.Zero, &staging) < 0)
            return false;
        _staging = staging;
        return true;
    }

    private bool Open()
    {
        IntPtr factory = IntPtr.Zero;
        try
        {
            if (CreateDXGIFactory1(ref _factoryId, out factory) < 0)
                return false;
            for (uint a = 0; ; a++)
            {
                IntPtr adapter = IntPtr.Zero;
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(factory, 12))(factory, a, &adapter) < 0)
                    return false;
                try
                {
                    for (uint o = 0; ; o++)
                    {
                        IntPtr output = IntPtr.Zero;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(adapter, 7))(adapter, o, &output) < 0)
                            break;
                        try
                        {
                            if (Matches(output))
                                return OpenOn(adapter, output);
                        }
                        finally
                        {
                            Free(ref output);
                        }
                    }
                }
                finally
                {
                    Free(ref adapter);
                }
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            Free(ref factory);
        }
    }

    private bool Matches(IntPtr output)
    {
        byte* description = stackalloc byte[96];
        if (((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(output, 7))(output, description) < 0)
            return false;
        int* rect = (int*)(description + 64);
        // A rotated monitor's texture is not in the desktop's orientation: left to the other way of capturing.
        return rect[0] == _bounds.Left
            && rect[1] == _bounds.Top
            && rect[2] == _bounds.Right
            && rect[3] == _bounds.Bottom
            && *(int*)(description + 84) is RotationIdentity or 0;
    }

    private bool OpenOn(IntPtr adapter, IntPtr output)
    {
        IntPtr output1 = IntPtr.Zero;
        try
        {
            int hr = D3D11CreateDevice(
                adapter,
                0,
                IntPtr.Zero,
                CreateBgraSupport | CreateVideoSupport,
                IntPtr.Zero,
                0,
                SdkVersion,
                out _device,
                out _,
                out _context
            );
            if (hr < 0)
            {
                hr = D3D11CreateDevice(
                    adapter,
                    0,
                    IntPtr.Zero,
                    CreateBgraSupport,
                    IntPtr.Zero,
                    0,
                    SdkVersion,
                    out _device,
                    out _,
                    out _context
                );
            }
            if (hr < 0)
            {
                LastError = hr;
                return false;
            }
            fixed (Guid* id = &_output1Id)
            {
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(output, 0))(output, id, &output1);
                if (hr < 0)
                {
                    LastError = hr;
                    Close();
                    return false;
                }
            }
            IntPtr duplication = IntPtr.Zero;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(output1, 22))(output1, _device, &duplication);
            if (hr < 0)
            {
                LastError = hr;
                Close();
                return false;
            }
            LastError = 0;
            _duplication = duplication;
            _version = 0;
            return true;
        }
        finally
        {
            Free(ref output1);
        }
    }

    private void Close()
    {
#if NET10_0_OR_GREATER
        ReleaseScalersLocked();
        _scalerUnavailable = false;
#endif
        Free(ref _pixelStaging);
        Free(ref _staging);
        Free(ref _frame);
        Free(ref _duplication);
        Free(ref _context);
        Free(ref _device);
        _version = 0;
        _cachedVersion = 0;
    }

    private static void* Slot(IntPtr instance, int index) => (*(void***)instance)[index];

    private static void Free(ref IntPtr instance)
    {
        if (instance == IntPtr.Zero)
            return;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(instance, 2))(instance);
        instance = IntPtr.Zero;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr adapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr featureLevels,
        uint levels,
        uint sdkVersion,
        out IntPtr device,
        out int level,
        out IntPtr context
    );
}
