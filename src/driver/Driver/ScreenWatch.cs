using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>
/// A live view of one of a computer's monitors, from its host. The events come on the connection's thread, one at a
/// time; the next message is read when a handler returns.
/// </summary>
public sealed class ScreenWatch : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly IDisposable _client;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task _reading = Task.CompletedTask;

    internal ScreenWatch(Stream stream, IDisposable client)
    {
        _stream = stream;
        _client = client;
    }

    /// <summary>The picture starts anew, at this size.</summary>
    public event Action<ScreenFormat>? FormatChanged;

    private readonly TaskCompletionSource<string> _offer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>WebRTC description from the authenticated Host.</summary>
    public Task<string> Offer => _offer.Task;

    /// <summary>Returns the viewer description to this Host connection.</summary>
    public Task AnswerAsync(string answer) => SendAsync(ScreenMessage.Answer, ScreenWire.EncodeWaiting(answer));

    /// <summary>Why there is no picture now; an empty text when there is again.</summary>
    public event Action<string>? WaitingChanged;

    /// <summary>The connection ended; why, when it was not closed from here.</summary>
    public event Action<string?>? Ended;

    internal void Start() => _reading = Task.Run(ReadAsync);

    /// <summary>Asks for another monitor, size or rate; the picture starts anew.</summary>
    public Task RequestAsync(ScreenRequest request) => SendAsync(ScreenMessage.Request, ScreenWire.Encode(request));

    private async Task SendAsync(ScreenMessage kind, byte[] content)
    {
        await _writing.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            await ScreenWire.WriteAsync(_stream, kind, content, _stop.Token).ConfigureAwait(false);
        }
        finally
        {
            _writing.Release();
        }
    }

    private async Task ReadAsync()
    {
        string? why = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                (ScreenMessage kind, byte[] content) = await ScreenWire.ReadAsync(_stream, _stop.Token).ConfigureAwait(false);
                switch (kind)
                {
                    case ScreenMessage.Format:
                        FormatChanged?.Invoke(ScreenWire.DecodeFormat(content));
                        break;
                    case ScreenMessage.Offer:
                        _offer.TrySetResult(ScreenWire.DecodeWaiting(content));
                        break;

                    case ScreenMessage.Waiting:
                        why = ScreenWire.DecodeWaiting(content);
                        if (why.Length > 0)
                            _offer.TrySetException(new IOException(why));
                        WaitingChanged?.Invoke(why);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Closed from here.
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            if (!_stop.IsCancellationRequested)
                why = exception.Message;
        }
        _offer.TrySetException(new IOException(why ?? "Desktop connection closed."));
        Ended?.Invoke(why);
    }

    /// <summary>Closes the view.</summary>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _client.Dispose();
        try
        {
            await _reading.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // It ended with the connection.
        }
        _stop.Dispose();
        _writing.Dispose();
    }
}
