using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Machine;

// The next requested sequence acknowledges only complete, flushed fragments.
// An interrupted batch can be replayed starting at any unacknowledged frame.
internal sealed class RecordingQueue
{
    internal const int Limit = 16 * 1024 * 1024;
    private readonly Queue<Frame> pending = new();
    private sealed record Frame(byte[] Data, long Ticks, long Origin, int Width, int Height);
    private readonly SemaphoreSlim changed = new(0, 1);
    private int buffered;
    private long first;
    private long? end;
    internal long Bytes { get; private set; }

    internal void Append(byte[] data, long ticks, long origin, int width, int height)
    {
        lock (pending)
        {
            if (end != null || data.Length > Limit - buffered || pending.Count >= 4096)
                throw new IOException("Recording transfer backlog exceeded the Host buffer.");
            pending.Enqueue(new Frame(data, ticks, origin, width, height));
            buffered += data.Length;
            Bytes += data.Length;
            if (changed.CurrentCount == 0)
                changed.Release();
        }
    }

    internal void Complete(long ticks = 0)
    {
        lock (pending)
        {
            end ??= ticks;
            if (changed.CurrentCount == 0)
                changed.Release();
        }
    }

    internal async Task SendAsync(Stream stream, CancellationToken token)
    {
        var request = new byte[8];
        using var timeout = new CancellationTokenSource();
        using var stopReg = token.Register(static s => ((CancellationTokenSource)s!).Cancel(), timeout);
        using var close = timeout.Token.Register(static s => ((Stream)s!).Dispose(), stream);
        var batch = new MemoryStream();
        var writer = new BinaryWriter(batch);
        try
        {
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                for (int at = 0; at < request.Length; )
                {
                    int n = await stream.ReadAsync(request, at, request.Length - at, timeout.Token).ConfigureAwait(false);
                    if (n == 0)
                        return;
                    at += n;
                }
                long next = BitConverter.ToInt64(request, 0);
                // Wait only when the receiver has caught up. Clear stale signals under
                // the same lock used by Append so new frames cannot miss the waiter.
                bool wait;
                lock (pending)
                {
                    wait = next == first + pending.Count && end == null;
                    if (wait)
                        changed.Wait(0);
                }
                if (wait)
                    await changed.WaitAsync(1000, timeout.Token).ConfigureAwait(false);
                if (batch.Capacity > 1024 * 1024)
                {
                    writer.Dispose();
                    batch = new MemoryStream();
                    writer = new BinaryWriter(batch);
                }
                else
                    batch.SetLength(0);
                int count = 0;
                long? duration;
                lock (pending)
                {
                    if (next < first || next > first + pending.Count)
                        return;
                    while (first < next)
                    {
                        buffered -= pending.Dequeue().Data.Length;
                        first++;
                    }
                    duration = end;
                    writer.Write(0);
                    foreach (var frame in pending)
                    {
                        writer.Write(frame.Data.Length);
                        writer.Write(frame.Ticks);
                        writer.Write(frame.Origin);
                        writer.Write(frame.Width);
                        writer.Write(frame.Height);
                        writer.Write(frame.Data);
                        count++;
                        if (batch.Length >= 256 * 1024)
                            break;
                    }
                }
                bool done = count == 0 && duration.HasValue;
                if (done)
                    writer.Write(duration.GetValueOrDefault());
                batch.Position = 0;
                writer.Write(done ? -1 : count);
                await stream.WriteAsync(batch.GetBuffer(), 0, (int)batch.Length, timeout.Token).ConfigureAwait(false);
                timeout.CancelAfter(Timeout.Infinite);
                if (done)
                    return;
            }
        }
        finally
        {
            writer.Dispose();
        }
    }
}
