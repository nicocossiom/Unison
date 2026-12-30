using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using CommunityToolkit.Mvvm.ComponentModel;
using Unison.Client;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A choice of which screen recordings a run keeps.</summary>
/// <param name="Value">The choice.</param>
/// <param name="Text">It in words.</param>
/// <param name="Tip">Short explanation shown in tooltips.</param>
public sealed record RecordingOption(ScreenRecordings Value, string Text, string Tip)
{
    /// <summary>The choices, the usual one first.</summary>
    public static IReadOnlyList<RecordingOption> All { get; } =
    [
        new(ScreenRecordings.Never, UiText.NoRecording, UiText.LiveViewingRemainsAvailableOnSupportedHosts),
        new(ScreenRecordings.OnFailure, UiText.VideoIfItFails, UiText.RecordsEachAppAndSavesTheVideo),
        new(ScreenRecordings.Always, UiText.VideoAlways, UiText.SavesVideoOfEachConnectedAppEven),
    ];

    /// <inheritdoc/>
    public override string ToString() => Text;
}

/// <summary>A choice of replay playback speed.</summary>
/// <param name="Factor">Time multiplier (e.g. 0.5, 1, 2, 4, 8).</param>
/// <param name="Text">Short label such as "1×".</param>
public sealed record PlaybackSpeedOption(double Factor, string Text)
{
    /// <summary>Standard playback speeds, 1× default.</summary>
    public static IReadOnlyList<PlaybackSpeedOption> All { get; } =
    [new(0.5, "0.5×"), new(1.0, "1×"), new(2.0, "2×"), new(4.0, "4×"), new(8.0, "8×")];

    /// <summary>Real-time (1×) speed.</summary>
    public static PlaybackSpeedOption Normal => All[1];

    /// <inheritdoc/>
    public override string ToString() => Text;
}

/// <summary>A choice of how fast a run goes.</summary>
/// <param name="Value">The speed.</param>
/// <param name="Text">It in words.</param>
/// <param name="Tip">Short explanation shown in tooltips.</param>
public sealed record SpeedOption(RunSpeed Value, string Text, string Tip)
{
    /// <summary>The choices, the usual one first.</summary>
    public static IReadOnlyList<SpeedOption> All { get; } =
    [
        new(RunSpeed.Full, UiText.FullSpeed, UiText.RunsActionsAsFastAsTheApp),
        new(RunSpeed.Watchable, UiText.Watchable, UiText.AddsBriefPausesAndHighlightsClicksTyping),
        new(RunSpeed.Slow, UiText.Slow, UiText.StepsSlowlyWithClearVisualHighlightsBest),
    ];

    /// <summary>The choice of a speed.</summary>
    public static SpeedOption Of(RunSpeed speed) => All.FirstOrDefault(each => each.Value == speed) ?? All[0];

    /// <inheritdoc/>
    public override string ToString() => Text;
}

/// <summary>A choice of how a run shows the apps it launches.</summary>
/// <param name="Value">The choice; null for each computer's usual.</param>
/// <param name="Text">It in words.</param>
/// <param name="Tip">Short explanation shown in tooltips.</param>
public sealed record AppWindowsOption(AppWindows? Value, string Text, string Tip)
{
    /// <summary>The choices, the usual one first.</summary>
    public static IReadOnlyList<AppWindowsOption> All { get; } =
    [
        new(null, UiText.AppsAsUsual, UiText.UsesEachComputerSDefaultWindowPlacement),
        new(AppWindows.Background, UiText.KeepAppsInTheBackground, UiText.LaunchesTestAppsBehindYourActiveWindows),
        new(AppWindows.Headless, UiText.Headless, UiText.RunsAppsOnASeparateWindowsDesktop),
        new(AppWindows.Front, UiText.AppsInFront, UiText.BringsTestAppsToTheForegroundSo),
    ];

    /// <inheritdoc/>
    public override string ToString() => Text;
}

/// <summary>A computer's recording of a session of a run: its entry in the run's files.</summary>
/// <param name="Computer">The computer.</param>
/// <param name="Entry">The entry's path in the run's files.</param>
public sealed record RecordingChoice(string Computer, string Entry)
{
    /// <inheritdoc/>
    public override string ToString() => Computer;

    internal static RecordingChoice? ForStep(IEnumerable<RecordingChoice> choices, IEnumerable<StepLine> lines)
    {
        string? app = lines.LastOrDefault(line => !string.IsNullOrEmpty(line.App) && line.Kind == "Action")?.App;
        if (app is null)
            return null;
        string slug = new([.. app.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')]);
        var matches = choices
            .Where(choice =>
            {
                string file = System.IO.Path.GetFileNameWithoutExtension(choice.Entry);
                int separator = file.IndexOf('-');
                return separator > 0
                    && int.TryParse(file[..separator], out _)
                    && file[(separator + 1)..].StartsWith(slug + "--", StringComparison.Ordinal);
            })
            .Take(2)
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }
}

/// <summary>An app's controls saved at the end of a step: its file in the run's files.</summary>
/// <param name="App">The app, as the file names it.</param>
/// <param name="File">The file's path in the run's files.</param>
public sealed record TreeChoice(string App, string File)
{
    /// <inheritdoc/>
    public override string ToString() => App;
}

/// <summary>One presented image. The decoder owns the reusable compositor surface.</summary>
public sealed class VideoPicture : IDisposable
{
    /// <summary>Dimensions of the decoded picture in physical pixels.</summary>
    public PixelSize PixelSize { get; }
    /// <summary>CPU-backed image owned by this picture, if present.</summary>
    public WriteableBitmap? Bitmap { get; }
    /// <summary>GPU surface borrowed from the decoder, if present.</summary>
    public CompositionDrawingSurface? Surface { get; }

    /// <summary>Takes ownership of a decoded bitmap.</summary>
    /// <param name="bitmap">Bitmap released when this picture is disposed.</param>
    public VideoPicture(WriteableBitmap bitmap) => (Bitmap, PixelSize) = (bitmap, bitmap.PixelSize);

    /// <summary>References a compositor surface owned by the decoder.</summary>
    /// <param name="surface">The surface used by the video presenter.</param>
    /// <param name="size">Dimensions of the visible frame in pixels.</param>
    public VideoPicture(CompositionDrawingSurface surface, PixelSize size) => (Surface, PixelSize) = (surface, size);

    /// <inheritdoc/>
    public void Dispose() => Bitmap?.Dispose();
}

/// <summary>Decodes ordered batches and produces a picture for presentation.</summary>
public interface IReplayDecoder : IDisposable
{
    /// <summary>Opens the device while the client requests a preview ticket.</summary>
    /// <returns>A task that completes when decoding can start.</returns>
    Task PrepareAsync() => Task.CompletedTask;

    /// <summary>Decodes an ordered batch while retaining reference frames for presentation.</summary>
    /// <param name="moment">The encoded frames up to the requested instant.</param>
    /// <returns>An operation that completes once the picture is ready.</returns>
    ValueTask DecodeAsync(ScreenMoment moment);
    /// <summary>Gets the most recently decoded picture.</summary>
    /// <returns>A picture owned by the caller.</returns>
    VideoPicture Render();
}

/// <summary>
/// A computer's screen as a run's recording shows it at a moment, painted from what the server sends: the frames since
/// the moment shown, or from the key point before the one asked. One request at a time; while one is out, only the last
/// moment asked for is kept, so moving the timeline fast asks only for where it stops.
/// </summary>
public sealed partial class ScreenReplay : ObservableObject
{
    /// <summary>Platform factory for a decoder dedicated to one playback session.</summary>
    public static Func<IReplayDecoder>? CreateDecoder { get; set; }
    /// <summary>Optional platform hook that prepares a decoder without starting capture.</summary>
    public static Action? PrewarmDecoder { get; set; }
    private IReplayDecoder? _decoder;
    private readonly object _pictureLock = new();
    private VideoPicture? _picture;
    private volatile string? _entry;
    private long _shownTicks;
    private (ServerClient Client, string Run, string Entry, long Ticks)? _wanted;
    private bool _asking;

    /// <summary>Raised when the picture changed, for the view to draw it again.</summary>
    public event Action? Changed;

    /// <summary>Why there is no picture, in words; empty when there is one.</summary>
    [ObservableProperty]
    public partial string Note { get; private set; } = "";

    /// <summary>The last recording the server could not read, by its entry.</summary>
    public string? Unreadable { get; private set; }

    /// <summary>When the recording shown starts, in UTC ticks of the run's clock; 0 until known.</summary>
    [ObservableProperty]
    public partial long FirstTicks { get; private set; }

    /// <summary>When the recording shown ends so far; 0 until known.</summary>
    [ObservableProperty]
    public partial long LastTicks { get; private set; }

    /// <summary>Draws the picture with the lock held, for a view.</summary>
    /// <param name="draw">Callback that borrows the current picture for the duration of the call.</param>
    public void Draw(Action<VideoPicture> draw)
    {
        lock (_pictureLock)
        {
            if (_picture is { } picture)
                draw(picture);
        }
    }

    /// <summary>Forgets the picture: another run or none is shown.</summary>
    /// <param name="note">Explanation to show in place of the picture.</param>
    public void Clear(string note = "")
    {
        _wanted = null;
        _entry = null;
        _shownTicks = 0;
        FirstTicks = 0;
        LastTicks = 0;
        VideoPicture? old;
        lock (_pictureLock)
        {
            old = _picture;
            _picture = null;
            _decoder?.Dispose();
            _decoder = null;
        }
        old?.Dispose();
        Note = note;
        Changed?.Invoke();
    }

    /// <summary>Shows a moment of a recording, in UTC ticks of the run's clock.</summary>
    /// <param name="client">Authenticated client for the selected server.</param>
    /// <param name="run">Identifier of the run being displayed.</param>
    /// <param name="entry">Recording entry in the run artifacts.</param>
    /// <param name="ticks">Playback position in 100-nanosecond units.</param>
    /// <returns>A task representing the requested picture update.</returns>
    public async Task ShowAsync(ServerClient client, string run, string entry, long ticks)
    {
        _wanted = (client, run, entry, ticks);
        if (_asking)
            return;
        _asking = true;
        try
        {
            while (_wanted is { } wanted)
            {
                _wanted = null;
                if (wanted.Entry != _entry)
                {
                    Clear();
                    _entry = wanted.Entry;
                    _shownTicks = 0;
                }
                if (wanted.Ticks == _shownTicks && wanted.Ticks != long.MaxValue)
                    continue;
                ScreenMoment moment;
                try
                {
                    moment = await wanted.Client.Server.RecordingMomentAsync(wanted.Run, wanted.Entry, _shownTicks, wanted.Ticks);
                }
                catch (StreamJsonRpc.RemoteInvocationException refused)
                {
                    Clear(refused.Message);
                    Unreadable = wanted.Entry;
                    continue;
                }
                if (_entry != wanted.Entry)
                    continue;
                if (wanted.Ticks == long.MaxValue && moment.LastTicks == _shownTicks && moment.Frames.Count == 0 && _shownTicks > 0)
                    continue;
                FirstTicks = moment.FirstTicks;
                LastTicks = moment.LastTicks;
                try
                {
                    if (moment.Frames.Count == 0 && wanted.Ticks < moment.FirstTicks)
                    {
                        lock (_pictureLock)
                        {
                            _picture?.Dispose();
                            _picture = null;
                        }
                    }
                    else
                        await PaintAsync(moment, wanted.Entry);
                }
                catch (Exception error)
                {
                    Clear(error.Message);
                    continue;
                }
                _shownTicks = wanted.Ticks == long.MaxValue ? moment.LastTicks : wanted.Ticks;
                Note =
                    _picture is not null ? ""
                    : moment.FirstTicks == 0 ? UiText.NothingRecordedYet
                    : UiText.TheRecordingStartsLater;
                Changed?.Invoke();
            }
        }
        finally
        {
            _asking = false;
        }
    }

    /// <summary>
    /// Decodes H.264 off the UI thread and publishes the picture only if the selected recording is still current.
    /// </summary>
    private Task PaintAsync(ScreenMoment moment, string entry) =>
        Task.Run(async () =>
        {
            if (moment.Frames.Count == 0)
                return;
            IReplayDecoder? decoder;
            lock (_pictureLock)
            {
                decoder = _decoder;
                _decoder = null;
            }
            VideoPicture? old = null;
            try
            {
                decoder ??=
                    CreateDecoder?.Invoke() ?? throw new PlatformNotSupportedException(UiText.DownloadTheMp4ToPlayItOn);
                await decoder.DecodeAsync(moment);
                if (_entry != entry) return;
                var made = decoder.Render();
                lock (_pictureLock)
                {
                    if (_entry != entry)
                        old = made;
                    else
                    {
                        old = _picture;
                        _picture = made;
                        _decoder = decoder;
                        decoder = null;
                    }
                }
            }
            finally
            {
                decoder?.Dispose();
                if (old != null)
                    Avalonia.Threading.Dispatcher.UIThread.Post(old.Dispose);
            }
        });
}

/// <summary>The properties of a control, in rows.</summary>
public static class PropertyRows
{
    /// <summary>What there is to say of a control, as the Apps page lists it.</summary>
    public static IEnumerable<PropertyRow> Of(ControlInfo info)
    {
        yield return new PropertyRow("Target", info.Path);
        yield return new PropertyRow("Type", info.Type);
        if (info.Name.Length > 0)
            yield return new PropertyRow("Name", info.Name);
        if (info.Text.Length > 0)
            yield return new PropertyRow("Text", info.Text);
        if (info.Value is { } value)
            yield return new PropertyRow("Value", value);
        if (info.Checked is { } isChecked)
            yield return new PropertyRow("Checked", isChecked ? "yes" : "no");
        yield return new PropertyRow(
            "State",
            string.Join(
                ", ",
                new[]
                {
                    info.Enabled ? "enabled" : "disabled",
                    info.Visible ? "visible" : "hidden",
                    info.Focused ? "focused" : null,
                }.OfType<string>()
            )
        );
        yield return new PropertyRow("Bounds", info.Bounds);
        if (info.Capabilities.Count > 0)
            yield return new PropertyRow("Can", string.Join(", ", info.Capabilities));
        foreach ((string name, string text) in info.Properties.OrderBy(each => each.Key, StringComparer.OrdinalIgnoreCase))
            yield return new PropertyRow(name, text);
    }
}
