using System;
using System.Collections.Generic;
using System.IO;

namespace Unison.Machine;

/// <summary>Which application videos a run keeps with its results.</summary>
public enum ScreenRecordings
{
    /// <summary>Keep application recordings only when a test in the session failed.</summary>
    OnFailure,

    /// <summary>Keep each application recording in the session results.</summary>
    Always,

    /// <summary>Nothing is recorded: for runs measuring performance.</summary>
    Never,
}

/// <summary>What to paint to show a moment of a recording, sent instead of the whole recording.</summary>
/// <param name="Format">
/// The picture starts anew at this size, the frames from a key point on; null when the frames go on from the moment
/// already shown.
/// </param>
/// <param name="Frames">The frames to paint, oldest first.</param>
/// <param name="FirstTicks">When the recording's first frame was captured, in UTC ticks; 0 when it is empty.</param>
/// <param name="LastTicks">When its last frame so far was captured.</param>
public sealed record ScreenMoment(ScreenFormat? Format, IReadOnlyList<ScreenFrame> Frames, long FirstTicks, long LastTicks);

/// <summary>
/// Indexes H.264 fragments in a Host MP4 for incremental replay and seeking.
/// </summary>
public sealed partial class ScreenRecording : IDisposable
{
    private readonly FileStream _file;
    private readonly List<Mark> _marks = [];
    private readonly byte[] _scratch = new byte[112];
    private long _scanned;

    /// <summary>Opens a recording and finds its frames; a last message cut short is left out.</summary>
    public ScreenRecording(string path)
    {
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        try
        {
            Refresh();
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    /// <summary>Finds the frames added since it was last read, for a recording still growing.</summary>
    public void Refresh()
    {
        lock (_marks)
        {
            ScanMp4(refreshTail: true);
        }
    }

    /// <summary>How many frames it holds.</summary>
    public int Count
    {
        get
        {
            lock (_marks)
                return _marks.Count;
        }
    }

    /// <summary>When its first frame was captured, in UTC ticks of the recorded computer's clock; 0 when empty.</summary>
    public long FirstTicks
    {
        get
        {
            lock (_marks)
                return _marks.Count == 0 ? 0 : _marks[0].Ticks;
        }
    }

    /// <summary>When its last frame was captured; 0 when empty.</summary>
    public long LastTicks
    {
        get
        {
            lock (_marks)
                return _marks.Count == 0 ? 0 : _marks[_marks.Count - 1].Ticks + _tail;
        }
    }

    /// <summary>
    /// What to paint to show a moment: the format of the key point before it, and the frames from there up to that moment.
    /// </summary>
    public (ScreenFormat? Format, IReadOnlyList<ScreenFrame> Frames) At(long ticks)
    {
        lock (_marks)
            return Read(ticks);
    }

    /// <summary>
    /// What to paint to go from a moment already shown to another: only the frames between them when no key point lies
    /// there, else what <see cref="At"/> gives. So does a moment before the one shown, or none shown (0 or less).
    /// </summary>
    /// <param name="shownTicks">The moment shown now, in UTC ticks of the recorded computer's clock.</param>
    /// <param name="ticks">The moment to show.</param>
    public ScreenMoment Since(long shownTicks, long ticks)
    {
        lock (_marks)
        {
            long first = _marks.Count == 0 ? 0 : _marks[0].Ticks;
            long last = _marks.Count == 0 ? 0 : _marks[_marks.Count - 1].Ticks + _tail;
            int until = LastAtOrBefore(ticks);
            int next = LastAtOrBefore(shownTicks) + 1;
            if (shownTicks <= 0 || ticks < shownTicks || until < 0 || KeyOf(until) >= next)
            {
                (ScreenFormat? format, IReadOnlyList<ScreenFrame> frames) = Read(ticks);
                return new ScreenMoment(format, frames, first, last);
            }
            List<ScreenFrame> added = [];
            for (int i = next; i <= until; i++)
                added.Add(ReadFrame(i));
            return new ScreenMoment(null, added, first, last);
        }
    }

    /// <summary>Next bounded batch for a live viewer. Skip earlier groups once a newer keyframe is available.</summary>
    public IReadOnlyList<ScreenFrame> LiveAfter(long frameId)
    {
        lock (_marks)
        {
            var (start, count) = LiveRange(frameId);
            if (count == 0)
                return [];
            var result = new ScreenFrame[count];
            for (int i = 0; i < count; i++)
                result[i] = ReadFrame(start + i);
            return result;
        }
    }

    // Caller holds the index lock. Always allow one complete picture, even above the batch budget.
    private (int Start, int Count) LiveRange(long frameId)
    {
        if (frameId < 0)
            throw new ArgumentOutOfRangeException(nameof(frameId));
        if (frameId >= _marks.Count)
            return (0, 0);
        int start = Math.Max((int)frameId, KeyOf(_marks.Count - 1));
        int count = 0;
        long bytes = 0;
        while (start + count < _marks.Count && count < 60)
        {
            bytes += _marks[start + count].Length;
            if (bytes > 4 * 1024 * 1024 && count != 0)
                break;
            count++;
        }
        return (start, count);
    }

    internal (ScreenFrame Frame, bool Key)[] LiveFramesAfter(long frameId)
    {
        lock (_marks)
        {
            ScanMp4(refreshTail: false);
            var (start, count) = LiveRange(frameId);
            if (count == 0)
                return [];
            var result = new (ScreenFrame Frame, bool Key)[count];
            for (int i = 0; i < count; i++)
                result[i] = (ReadFrame(start + i), _marks[start + i].Key);
            return result;
        }
    }

    private int LastAtOrBefore(long ticks)
    {
        int last = -1;
        for (int low = 0, high = _marks.Count - 1; low <= high; )
        {
            int middle = (low + high) / 2;
            if (_marks[middle].Ticks <= ticks)
            {
                last = middle;
                low = middle + 1;
            }
            else
                high = middle - 1;
        }
        return last;
    }

    /// <summary>The key point a frame paints on: the frame itself when it follows a format, else the last one before it.</summary>
    private int KeyOf(int frame)
    {
        int key = frame;
        while (key > 0 && !_marks[key].Key)
            key--;
        return key;
    }

    private (ScreenFormat? Format, IReadOnlyList<ScreenFrame> Frames) Read(long ticks)
    {
        int last = LastAtOrBefore(ticks);
        if (last < 0)
            return (null, []);
        int first = KeyOf(last);
        ScreenFormat format = _mp4Format!;
        List<ScreenFrame> frames = new(last - first + 1);
        for (int i = first; i <= last; i++)
            frames.Add(ReadFrame(i));
        return (format, frames);
    }

    private byte[] Read(long at, int length)
    {
        byte[] content = new byte[length];
        ReadInto(at, content, 0, length);
        return content;
    }

    private void ReadInto(long at, byte[] buffer, int offset, int length)
    {
        _file.Position = at;
        if (!Fill(buffer, offset, length))
            throw new EndOfStreamException("The recording ended early.");
    }

    private bool Fill(byte[] buffer, int offset, int length)
    {
        int filled = 0;
        while (filled < length)
        {
            int read = _file.Read(buffer, offset + filled, length - filled);
            if (read == 0)
                return false;
            filled += read;
        }
        return true;
    }

    /// <inheritdoc/>
    public void Dispose() => _file.Dispose();

    private readonly record struct Mark(long At, int Length, long Ticks, bool Key);
}
