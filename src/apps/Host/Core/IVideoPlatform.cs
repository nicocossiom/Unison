using System;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

/// <summary>Reads frames from one application for the lifetime of a capture session.</summary>
internal interface IAppCapture : IDisposable
{
    /// <summary>Requests a frame from the application.</summary>
    /// <param name="ui">Automation endpoint associated with the captured process.</param>
    /// <param name="previous">Identifier of the previous frame used to detect changes.</param>
    /// <param name="cancellation">Cancels the pending capture.</param>
    /// <returns>The capture result, including whether the image changed.</returns>
    Task<CapturedFrame> ReadAsync(
        IUiAutomation ui, long previous, CancellationToken cancellation);
}

/// <summary>Provides the capture and encoding capabilities of the current Host platform.</summary>
internal interface IVideoPlatform
{
    /// <summary>Opens an application capture session.</summary>
    /// <param name="processId">Local process that owns the application windows.</param>
    /// <returns>A capture session owned by the caller.</returns>
    IAppCapture CreateCapture(int processId);

    /// <summary>Gets whether video recording is available on this Host.</summary>
    bool SupportsVideo { get; }

    /// <summary>Creates a video writer for a managed test run.</summary>
    /// <param name="path">Destination recording path.</param>
    /// <param name="fps">Target frame rate in frames per second.</param>
    /// <param name="bitrate">Target encoder bitrate in bits per second.</param>
    /// <param name="width">Output width in pixels.</param>
    /// <param name="height">Output height in pixels.</param>
    /// <param name="queue">Optional queue for delivering encoded fragments.</param>
    /// <returns>A writer the caller must dispose to finalize the recording.</returns>
    IVideoFile CreateRecording(string path, int fps, int bitrate, int width, int height, RecordingQueue? queue);

    /// <summary>Prepares an encoder for the next recording.</summary>
    void PrewarmVideo();

    /// <summary>Releases unused video resources without interrupting active sessions.</summary>
    void ReleaseIdleVideo();
}
