using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Server;

/// <summary>
/// Keeps how busy computers have been lately, sampled every few seconds: the server's own computer always, another
/// computer only while someone asks for it, through its host, and for a little while after.
/// </summary>
public sealed class MachineWatch : IDisposable
{
    /// <summary>Time between samples.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    /// <summary>How many samples each computer keeps: an hour.</summary>
    public const int Kept = 1800;

    /// <summary>How long a computer is still sampled after it was last asked for.</summary>
    public static readonly TimeSpan Unwatched = TimeSpan.FromSeconds(30);

    private readonly MachineMonitor _monitor = new();
    private readonly Queue<MachineSample> _own = new();
    private readonly Dictionary<string, Watched> _computers = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();

    private readonly bool _always;
    private DateTime _ownAsked;

    /// <summary>Starts sampling the computer it runs on.</summary>
    /// <param name="always">
    /// Whether it is sampled all the time, for an hour's history; otherwise, as other computers, only while someone asks
    /// for it and for a little while after.
    /// </param>
    public MachineWatch(bool always)
    {
        _always = always;
        _ = Task.Run(SampleOwnAsync);
    }

    /// <summary>The samples of the computer it runs on taken after a time (UTC ticks), oldest first, at most the newest <paramref name="most"/>.</summary>
    public IReadOnlyList<MachineSample> Own(long afterUtcTicks, int most = Kept)
    {
        lock (_gate)
        {
            _ownAsked = DateTime.UtcNow;
            return Newest(_own, afterUtcTicks, most);
        }
    }

    /// <summary>
    /// The samples of another computer taken after a time (its host's UTC ticks), oldest first; starts sampling it
    /// through its host when not yet, so the first answer may be empty.
    /// </summary>
    /// <param name="computer">The computer.</param>
    /// <param name="afterUtcTicks">Only samples after this.</param>
    /// <param name="most">At most this many, the newest.</param>
    /// <param name="host">Where its host is now, or null once it is down.</param>
    public IReadOnlyList<MachineSample> Of(string computer, long afterUtcTicks, int most, Func<PreparedComputer?> host)
    {
        lock (_gate)
        {
            if (!_computers.TryGetValue(computer, out Watched? watched))
            {
                watched = new Watched();
                _computers[computer] = watched;
                _ = Task.Run(() => SampleAsync(computer, watched, host));
            }
            watched.Asked = DateTime.UtcNow;
            return Newest(watched.Samples, afterUtcTicks, most);
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _stop.Cancel();

    private async Task SampleOwnAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            bool watched;
            lock (_gate)
                watched = _always || DateTime.UtcNow - _ownAsked <= Unwatched;
            if (watched)
            {
                MachineSample sample = _monitor.Sample();
                lock (_gate)
                    Add(_own, sample);
            }
            try
            {
                await Task.Delay(Every, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task SampleAsync(string computer, Watched watched, Func<PreparedComputer?> host)
    {
        try
        {
            PreparedComputer? target = host();
            if (target is null)
                return;
            await using AutomationSession session = new(
                new SessionOptions
                {
                    Recordings = ScreenRecordings.Never,
                    ScreenshotSteps = false,
                    ShowFrame = false,
                    PauseWhenControlled = false,
                    ObserveOnly = true,
                }
            );
            Computer connected = await session
                .ConnectAsync(target.Address, target.Key, _stop.Token, target.Fingerprint)
                .ConfigureAwait(false);
            while (!_stop.IsCancellationRequested)
            {
                lock (_gate)
                {
                    if (DateTime.UtcNow - watched.Asked > Unwatched)
                        return;
                }
                if (host() is null)
                    return;
                MachineSample sample = await connected.SampleAsync(_stop.Token).ConfigureAwait(false);
                lock (_gate)
                    Add(watched.Samples, sample);
                await Task.Delay(Every, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            // The host went down or cannot be reached: asking again starts over.
        }
        finally
        {
            lock (_gate)
                _computers.Remove(computer);
        }
    }

    private static List<MachineSample> Newest(Queue<MachineSample> samples, long afterUtcTicks, int most)
    {
        List<MachineSample> after = [.. samples.Where(sample => sample.UtcTicks > afterUtcTicks)];
        return most > 0 && after.Count > most ? after.GetRange(after.Count - most, most) : after;
    }

    private static void Add(Queue<MachineSample> samples, MachineSample sample)
    {
        samples.Enqueue(sample);
        while (samples.Count > Kept)
            samples.Dequeue();
    }

    private sealed class Watched
    {
        public Queue<MachineSample> Samples { get; } = new();

        public DateTime Asked { get; set; }
    }
}
