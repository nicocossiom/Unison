using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Driver;

internal static class RecordingSignal
{
    internal static EventWaitHandle? TryOpen(string path)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            string canonical = Path.GetFullPath(path).ToUpperInvariant();
            string name = "Local\\Unison.Recording."
                + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
            return new EventWaitHandle(false, EventResetMode.AutoReset, name);
        }
        catch (Exception e) when (e is PlatformNotSupportedException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            return null;
        }
    }

    internal static void TrySet(EventWaitHandle? signal)
    {
        if (signal == null)
            return;
        try { signal.Set(); }
        catch (Exception e) when (e is ObjectDisposedException or IOException or UnauthorizedAccessException) { }
    }
}

internal sealed class RecordingReceiver(int fps)
{
    internal long Frames { get; private set; }
    internal long Bytes { get; private set; }
    private FragmentedMp4? writer;

    internal async Task RunAsync(
        Func<CancellationToken, Task<(Stream Stream, IDisposable Client)>> connect, Stream? file, CancellationToken token,
        Action<ScreenFrame, bool>? preview = null, Action? onFrame = null)
    {
        int delay = 100;
        int failures = 0;
        byte[] request = new byte[8];
        byte[] header = new byte[28];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var (stream, client) = await connect(token).ConfigureAwait(false);
                using (client)
                using (stream)
                using (var timeout = new CancellationTokenSource())
                using (var stopReg = token.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), timeout))
                {
                    while (true)
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(10));
                        var stepToken = timeout.Token;
                        BinaryPrimitives.WriteInt64LittleEndian(request, Frames);
                        await stream.WriteAsync(request, stepToken).ConfigureAwait(false);
                        await stream.ReadExactlyAsync(header.AsMemory(0, 4), stepToken).ConfigureAwait(false);
                        int count = BinaryPrimitives.ReadInt32LittleEndian(header);
                        if (count == -1)
                        {
                            await stream.ReadExactlyAsync(header.AsMemory(0, 8), stepToken).ConfigureAwait(false);
                            timeout.CancelAfter(Timeout.Infinite);
                            writer?.Extend(BinaryPrimitives.ReadInt64LittleEndian(header));
                            file?.Flush();
                            Bytes = file?.Length ?? 0;
                            onFrame?.Invoke();
                            return;
                        }
                        if (count is < 0 or > 4096)
                            throw new InvalidDataException("Invalid recording batch.");
                        for (int i = 0; i < count; i++)
                        {
                            await stream.ReadExactlyAsync(header, stepToken).ConfigureAwait(false);
                            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                            long ticks = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(4));
                            long origin = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(12));
                            int width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(20));
                            int height = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24));
                            if (length is <= 0 or > RecordingQueue.Limit || ticks < 0 ||
                                width is <= 0 or > 3840 || height is <= 0 or > 3840)
                                throw new InvalidDataException("Invalid recording frame.");
                            byte[] data = new byte[length];
                            await stream.ReadExactlyAsync(data, stepToken).ConfigureAwait(false);
                            if (preview != null)
                            {
                                preview(new ScreenFrame(++Frames, checked(origin + ticks), data), FragmentedMp4.IsKey(data));
                                continue;
                            }
                            writer ??= new FragmentedMp4(file!, width, height, fps);
                            try
                            {
                                writer.Append(data, ticks, origin);
                            }
                            catch (IOException error)
                            {
                                throw new InvalidDataException("Cannot write the recording.", error);
                            }
                            Frames++;
                        }
                        timeout.CancelAfter(Timeout.Infinite);
                        failures = 0;
                        delay = 100;
                        if (count > 0 && writer != null)
                            onFrame?.Invoke();
                    }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException
                or AutomationFailedException { Code: ErrorCodes.Timeout })
            {
                token.ThrowIfCancellationRequested();
                if (++failures >= 7)
                    throw new IOException("The recording connection could not be restored after seven attempts.", e);
                await Task.Delay(delay, token).ConfigureAwait(false);
                delay = Math.Min(2000, delay * 2);
            }
        }
    }
}
