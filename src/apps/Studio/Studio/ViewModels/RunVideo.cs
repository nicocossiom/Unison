using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

public interface IRunVideoPlayer
{
    Task PlayAsync(string offer, Func<string, Task> answer, Func<VideoPicture, Task> show, CancellationToken stop,
        Func<bool>? hostWaiting = null);
}

public sealed record VideoApplication(string Computer, RunningApp App)
{
    public override string ToString() => $"{Computer} · {App.App} ({App.ProcessId})";
}

public sealed partial class RunViewModel
{
    public static IRunVideoPlayer? DesktopPlayer { get; set; }
    public IReadOnlyList<string> PreviewProfiles { get; } = ["Original", "720p", "480p", "Auto"];

    [ObservableProperty]
    public partial int PreviewIndex { get; set; }

    partial void OnPreviewIndexChanged(int value)
    {
        if (value is 1 or 2 && CanReduceVideo && !WatchingVideo &&
            Watched is { Run.Finished: false } row && Main.Client is { } client)
            _ = PrepareAsync();

        async Task PrepareAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await client.Server.PrewarmPreviewAsync(row.Run.Id, timeout.Token);
            }
            catch (Exception)
            {
                // Optional hint. Watch still opens on demand and reports actual playback errors.
            }
        }
    }

    public bool CanReduceVideo => Main.Info?.ReducedVideo == true;
    public bool CanWatchVideo => ScreenReplay.CreateDecoder != null;
    public bool ShowApplicationVideo => CanWatchVideo || CanChangeVideoQuality;
    public bool CanChangeVideoQuality => Main.Info?.Tester == true;

    [ObservableProperty]
    public partial string? RunVideoProfile { get; set; }

    [ObservableProperty]
    public partial string OriginalQuality { get; private set; } = "";

    [RelayCommand]
    private async Task ChangeVideoQualityAsync()
    {
        if (Watched is not { Run.Finished: false } row || Main.Client is not { } client)
            return;
        try
        {
            if (RunVideoProfile is not string profile)
            {
                VideoStatus = UiText.ChooseAProfileToApplyToThis;
                return;
            }
            await client.Server.SetRunVideoQualityAsync(row.Run.Id, profile);
            VideoStatus = (UiText.Spanish ? $"Has solicitado el perfil «{UiText.Profile(profile)}». El cambio afecta a todas las aplicaciones, a quienes ven la ejecución en directo y a las grabaciones." : $"Requested {profile} for all apps, viewers and recordings in this run.");
        }
        catch (Exception error)
        {
            VideoStatus = error.Message;
        }
    }

    private CancellationTokenSource? _video;
    private int _search;

    [ObservableProperty]
    public partial IReadOnlyList<VideoApplication> VideoApps { get; private set; } = [];

    [ObservableProperty]
    public partial VideoApplication? VideoApp { get; set; }

    [ObservableProperty]
    public partial string VideoStatus { get; private set; } = "";

    [ObservableProperty]
    public partial VideoPicture? LivePicture { get; private set; }

    [ObservableProperty]
    public partial bool WatchingVideo { get; private set; }

    [RelayCommand]
    private async Task FindVideoAppsAsync()
    {
        if (Watched is not { Run.Finished: false } row || Main.Client is not { } client)
            return;
        int search = ++_search;
        VideoStatus = UiText.LookingForRunningApplicationsPrompt;
        try
        {
            var server = client.Server;
            var computers = (await server.LiveComputersAsync()).Where(c => c.Run == row.Run.Id);
            var results = await Task.WhenAll(
                computers.Select(async computer =>
                    (await server.ComputerAppsAsync(computer.Computer))
                        .Where(app => app.Launched)
                        .Select(app => new VideoApplication(computer.Computer, app))
                )
            );
            if (search != _search)
                return;
            VideoApps = results.SelectMany(group => group).ToArray();
            VideoApp = VideoApps.FirstOrDefault();
            if (VideoApp != null)
                ScreenReplay.PrewarmDecoder?.Invoke();
            VideoStatus = VideoApp == null ? UiText.NoHostLaunchedAppsYetTryAgain : "";
        }
        catch (Exception error)
        {
            if (search == _search)
                VideoStatus = error.Message;
        }
    }

    [RelayCommand]
    private async Task WatchVideoAsync()
    {
        if (
            ScreenReplay.CreateDecoder is not { } createDecoder
            || VideoApp is not { } choice
            || Main.Client is not { } client
            || Watched is not { Run.Finished: false } row
            || _video != null
        )
            return;
        ++_search;
        using var lifetime = new CancellationTokenSource();
        _video = lifetime;
        var stop = lifetime.Token;
        WatchingVideo = true;
        VideoStatus = (UiText.Spanish ? $"Conectando con {choice}…" : $"Connecting to {choice}…");
        var server = client.Server;
        try
        {
            using var decoder = createDecoder();
            var ready = Task.Run(decoder.PrepareAsync);
            try
            {
                int profile = CanReduceVideo ? PreviewIndex : 0;
                string? ticket =
                    await server.OpenPreviewAsync(row.Run.Id, choice.Computer, choice.App.ProcessId, choice.App.Port,
                        profile switch { 1 => 720, 2 => 480, 3 => -1, _ => 0 }, stop);
                async Task Show(VideoPicture bitmap) =>
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (stop.IsCancellationRequested)
                        {
                            bitmap.Dispose();
                            return;
                        }
                        var previous = LivePicture;
                        bool resized = previous?.PixelSize != bitmap.PixelSize;
                        LivePicture = bitmap;
                        previous?.Dispose();
                        if (previous == null || (profile == 3 && resized))
                        {
                            string quality = profile == 3 ? $"Auto · {bitmap.PixelSize.Height}p"
                                : profile is 1 or 2 ? PreviewProfiles[profile] : "Original";
                            VideoStatus = (UiText.Spanish ? $"En directo · {choice} · Servidor · {quality}" : $"Live · {choice} · Server · {quality}");
                        }
                    });

                if (ticket == null)
                {
                    VideoStatus = UiText.ApplicationVideoIsUnavailableTryAgainOnce;
                    return;
                }
                await Task.Run(async () =>
                {
                    await client.WatchRecordingAsync(ticket, async moment =>
                    {
                        await ready.ConfigureAwait(false);
                        stop.ThrowIfCancellationRequested();
                        await decoder.DecodeAsync(moment);
                        stop.ThrowIfCancellationRequested();
                        await Show(decoder.Render());
                    }, stop);
                }, stop);
            }
            finally
            {
                // Even a cancelled ticket or a skipped worker must finish opening before disposal.
                await ready.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (_video == lifetime)
                    ClearPicture();
            }
            if (!stop.IsCancellationRequested)
                VideoStatus = UiText.LiveViewEnded;
        }
        catch (Exception error)
        {
            if (!stop.IsCancellationRequested)
                VideoStatus = error.Message;
        }
        finally
        {
            if (_video == lifetime)
                ClearPlayer();
        }
    }

    private void ClearPlayer()
    {
        _video = null;
        WatchingVideo = false;
        ClearPicture();
    }

    private void ClearPicture()
    {
        var picture = LivePicture;
        LivePicture = null;
        picture?.Dispose();
    }

    [RelayCommand]
    public void StopRunVideo()
    {
        ++_search;
        _video?.Cancel();
        ClearPlayer();
        VideoStatus = "";
        VideoApps = [];
        VideoApp = null;
    }
}
