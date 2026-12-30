#if NET10_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace Unison.Host;

// One synchronous request at a time. Frame layout matches Native/Encoder.cpp.
internal sealed class EncoderProcess : IDisposable
{
    private const int Header = 40;
    private const int DefaultMinCapacity = 1920 * 1080 * 2;
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor view;
    private readonly EventWaitHandle request, reply;
    private readonly Process? process;
    private readonly int capacity;
    private int inputSize;
    private bool disposed;

    internal EncoderProcess(int width, int height, int fps, int rate, uint adapter)
    {
        string name = "Unison.Encoder." + Guid.NewGuid().ToString("N");
        inputSize = checked(width * height * 3 / 2);
        capacity = Math.Max(checked(width * height * 2), DefaultMinCapacity);
        mapping = MemoryMappedFile.CreateNew(name, Header + capacity);
        try
        {
            view = mapping.CreateViewAccessor();
            request = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".request");
            reply = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".reply");
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "UnisonEncoder.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = FormattableString.Invariant($"{name} {Environment.ProcessId} {width} {height} {fps} {rate} {adapter} {capacity}")
            };
            process = Process.Start(start) ?? throw new IOException("Cannot start the NVIDIA encoder.");
            Receive(10000);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool TryReset(int width, int height, int fps, int rate)
    {
        if (disposed || process == null || process.HasExited)
            return false;
        int required = checked(width * height * 2);
        if (required > capacity)
            return false;
        try
        {
            view.Write(0, 0L);
            view.Write(8, rate);
            view.Write(12, -1);
            view.Write(24, width);
            view.Write(28, height);
            view.Write(32, fps);
            view.Write(36, 0);
            request.Set();
            Receive(2500);
            inputSize = checked(width * height * 3 / 2);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void Receive(int timeout)
    {
        long end = Environment.TickCount64 + timeout;
        while (!reply.WaitOne(100))
        {
            if (process!.HasExited)
                throw new IOException($"NVIDIA encoder exited with code {process.ExitCode}.");
            if (Environment.TickCount64 >= end)
                throw new TimeoutException("NVIDIA encoder did not respond.");
        }
        Marshal.ThrowExceptionForHR(view.ReadInt32(16));
    }

    internal int ProcessFrame(byte[] input, long ticks, int rate, bool key, byte[] output)
    {
        if (input.Length != inputSize || rate <= 0)
            throw new ArgumentException("Invalid encoder input.");
        view.Write(0, ticks);
        view.Write(8, rate);
        view.Write(12, key ? 1 : 0);
        view.WriteArray(Header, input, 0, inputSize);
        request.Set();
        Receive(2500);
        int length = view.ReadInt32(20);
        if ((uint)length > output.Length)
            throw new InvalidDataException("Invalid encoded frame length.");
        view.ReadArray(Header, output, 0, length);
        return length;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        try
        {
            if (process != null)
            {
                view.Write(8, 0);
                request.Set();
                if (!process.WaitForExit(1500))
                    process.Kill();
            }
        }
        finally
        {
            process?.Dispose();
            reply?.Dispose();
            request?.Dispose();
            view?.Dispose();
            mapping.Dispose();
        }
    }
}
#endif
