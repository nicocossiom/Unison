using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Server;

// One transaction in flight. Each slot owns a decoder and encoder. Only the GPU
// device survives releasing the last slot, for a bounded warm period.
internal sealed class VideoWorker : IDisposable
{
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, "video-worker", "UnisonTranscoder.exe");
    private readonly SemaphoreSlim _gate = new(1);
    private readonly bool[] _slots;
    private readonly TimeSpan _idle;
    private readonly byte[] _header = new byte[12];
    private Process? _process;
    private CancellationTokenSource? _watchdog;
    private CancellationTokenRegistration _watchdogReg;
    private int _generation;
    private int _epoch;
    private bool _disposed;

    private readonly uint? _adapter;

    internal VideoWorker(int sessions, int idleSeconds, uint? adapter = null)
    {
        _adapter = adapter;
        _slots = new bool[Math.Clamp(sessions, 0, 8)];
        _idle = TimeSpan.FromSeconds(Math.Clamp(idleSeconds, 0, 600));
    }

    internal static uint? AdapterId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length == 8 && uint.TryParse(value, System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture, out uint id))
            return id;
        throw new ArgumentException("Use eight hexadecimal digits for the video adapter or leave it empty.");
    }

    internal int Capacity => OperatingSystem.IsWindows() && File.Exists(_path) ? _slots.Length : 0;

    private void Shutdown()
    {
        _watchdogReg.Dispose();
        _watchdogReg = default;
        _watchdog?.Dispose();
        _watchdog = null;
        if (_process is not { } process)
            return;
        _process = null;
        _generation++;
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }

    private void EnsureProcess()
    {
        if (_process != null)
            return;
        var started = Process.Start(new ProcessStartInfo(_path)
        {
            Arguments = _adapter?.ToString("X8") ?? "",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(_path)!,
        }) ?? throw new IOException("Video worker could not start.");
        _process = started;
        var watchdog = new CancellationTokenSource();
        _watchdog = watchdog;
        // Windows anonymous process pipes block synchronously; kill the worker on stall.
        _watchdogReg = watchdog.Token.UnsafeRegister(static s =>
        {
            try { ((Process)s!).Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }, started);
    }

    private (byte[] Data, bool Key) Exchange(int slot, int height, byte[] input)
    {
        var process = _process!;
        var watchdog = _watchdog!;
        watchdog.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            Stream send = process.StandardInput.BaseStream, read = process.StandardOutput.BaseStream;
            if (input.Length == 0)
            {
                BinaryPrimitives.WriteInt32LittleEndian(_header, slot);
                BinaryPrimitives.WriteInt32LittleEndian(_header.AsSpan(4), height);
                BinaryPrimitives.WriteInt32LittleEndian(_header.AsSpan(8), 0);
                send.Write(_header, 0, 12);
            }
            else
            {
                int total = 12 + input.Length;
                byte[] rented = ArrayPool<byte>.Shared.Rent(total);
                try
                {
                    BinaryPrimitives.WriteInt32LittleEndian(rented.AsSpan(0, 4), slot);
                    BinaryPrimitives.WriteInt32LittleEndian(rented.AsSpan(4, 4), height);
                    BinaryPrimitives.WriteInt32LittleEndian(rented.AsSpan(8, 4), input.Length);
                    Buffer.BlockCopy(input, 0, rented, 12, input.Length);
                    send.Write(rented, 0, total);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
            send.Flush();
            read.ReadExactly(_header, 0, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(_header);
            if (size is < -16777216 or > 16777216 || (input.Length == 0 && size != 0))
                throw new InvalidDataException("Invalid video worker response.");
            byte[] data = size == 0 ? [] : new byte[Math.Abs(size)];
            if (data.Length != 0)
                read.ReadExactly(data, 0, data.Length);
            watchdog.CancelAfter(Timeout.Infinite);
            return (data, size < 0);
        }
        catch
        {
            Shutdown();
            throw;
        }
    }

    internal sealed class Session(VideoWorker owner, int slot, int height) : IAsyncDisposable
    {
        private int _generation = -1;

        internal async Task<(byte[] Data, bool Key)> EncodeAsync(byte[] frame, bool reset, CancellationToken stop)
        {
            if (frame.Length is 0 or > 16777216)
                throw new InvalidDataException("Invalid video packet.");
            await owner._gate.WaitAsync(stop).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(owner._disposed, owner);
                if (owner._process is { HasExited: true })
                    owner.Shutdown();
                if (_generation != owner._generation && !reset)
                    throw new IOException("Worker stopped during playback.");
                owner.EnsureProcess();
                if (reset && _generation == owner._generation)
                    owner.Exchange(slot, height, []);
                _generation = owner._generation;
                var output = owner.Exchange(slot, height, frame);
                if (output.Data.Length == 0)
                    throw new IOException("GPU failed to transcode application video.");
                return output;
            }
            finally { owner._gate.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await owner._gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_generation == owner._generation && owner._process != null)
                {
                    if (owner._process.HasExited)
                        owner.Shutdown();
                    else
                        owner.Exchange(slot, height, []);
                }
            }
            finally
            {
                owner._slots[slot] = false;
                if (!owner._disposed && !Array.Exists(owner._slots, used => used))
                    _ = owner.ExpireAsync(++owner._epoch, owner._idle);
                owner._gate.Release();
            }
        }
    }

    // A hint must never queue behind active video or prolong an existing idle timer.
    // The child initializes D3D independently before reading its first packet.
    internal void Prewarm()
    {
        if (_idle == TimeSpan.Zero || Capacity == 0 || !_gate.Wait(0))
            return;
        try
        {
            if (_disposed || _process != null || Array.Exists(_slots, used => used))
                return;
            EnsureProcess();
            _ = ExpireAsync(++_epoch, TimeSpan.FromSeconds(Math.Min(10, _idle.TotalSeconds)));
        }
        finally { _gate.Release(); }
    }

    internal async Task<Session> OpenAsync(int height, CancellationToken stop)
    {
        await _gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int slot = Array.IndexOf(_slots, false);
            if (slot < 0)
                throw new IOException("All transcoding sessions are busy.");
            _epoch++;
            _slots[slot] = true;
            return new Session(this, slot, height);
        }
        finally { _gate.Release(); }
    }

    private async Task ExpireAsync(int epoch, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try { if (_epoch == epoch) Shutdown(); }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        _gate.Wait();
        try { _disposed = true; Shutdown(); }
        finally { _gate.Release(); }
    }
}
