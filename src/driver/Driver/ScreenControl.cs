using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>
/// A computer's pointer and, once taken, its mouse and keyboard, on a connection of their own so that a slow picture never
/// delays them. Consecutive moves are merged; presses, releases and keys keep their order.
/// </summary>
public sealed class ScreenControl : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly IDisposable _client;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly SemaphoreSlim _queued = new(0);
    private readonly LinkedList<ScreenInput> _queue = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _reading = Task.CompletedTask;
    private Task _sending = Task.CompletedTask;
    private Task _alive = Task.CompletedTask;

    internal ScreenControl(Stream stream, IDisposable client)
    {
        _stream = stream;
        _client = client;
    }

    /// <summary>The pointer moved, in the monitor's pixels.</summary>
    public event Action<ScreenCursor>? CursorMoved;

    /// <summary>Who controls the computer changed, or a request to take control was refused.</summary>
    public event Action<ScreenControlState>? StateChanged;

    /// <summary>The connection ended.</summary>
    public event Action? Ended;

    /// <summary>The state last heard.</summary>
    public ScreenControlState State { get; private set; } = new(false, null, null);

    internal void Start()
    {
        _reading = Task.Run(ReadAsync);
        _sending = Task.Run(SendQueuedAsync);
        _alive = Task.Run(KeepAliveAsync);
    }

    /// <summary>Follows another monitor's pointer; positions of input are in that monitor.</summary>
    public Task FollowAsync(int monitor) => WriteAsync(ScreenMessage.Follow, BitConverter.GetBytes(monitor));

    /// <summary>Asks for control, under a name. With a process, input that would land outside its windows is dropped.</summary>
    public Task TakeAsync(string name, int onlyProcess = 0) => WriteAsync(ScreenMessage.Take, ScreenWire.EncodeTake(name, onlyProcess));

    /// <summary>Gives control back; whatever is held is released.</summary>
    public Task ReleaseAsync() => WriteAsync(ScreenMessage.Release, []);

    /// <summary>Sends an input event, in order; a move replaces a move not yet sent.</summary>
    public void Send(ScreenInput input)
    {
        lock (_queue)
        {
            if (input.Kind == ScreenInputKind.Move && _queue.Last is { Value.Kind: ScreenInputKind.Move } last)
            {
                last.Value = input;
                return;
            }
            _queue.AddLast(input);
        }
        _queued.Release();
    }

    private async Task SendQueuedAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await _queued.WaitAsync(_stop.Token).ConfigureAwait(false);
                ScreenInput input;
                lock (_queue)
                {
                    input = _queue.First!.Value;
                    _queue.RemoveFirst();
                }
                await WriteAsync(ScreenMessage.Input, ScreenWire.Encode(input)).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The connection ended.
        }
    }

    private async Task KeepAliveAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(500, _stop.Token).ConfigureAwait(false);
                await WriteAsync(ScreenMessage.Alive, []).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The connection ended.
        }
    }

    private async Task WriteAsync(ScreenMessage kind, byte[] content)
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
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                (ScreenMessage kind, byte[] content) = await ScreenWire.ReadAsync(_stream, _stop.Token).ConfigureAwait(false);
                if (kind == ScreenMessage.Cursor)
                    CursorMoved?.Invoke(ScreenWire.DecodeCursor(content));
                else if (kind == ScreenMessage.Control)
                {
                    State = ScreenWire.DecodeControl(content);
                    StateChanged?.Invoke(State);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The connection ended.
        }
        if (State.Mine)
        {
            State = new ScreenControlState(false, null, null);
            StateChanged?.Invoke(State);
        }
        Ended?.Invoke();
    }

    /// <summary>Closes the connection; the host then releases whatever it held.</summary>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _client.Dispose();
        try
        {
            await Task.WhenAll(_reading, _sending, _alive).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // They ended with the connection.
        }
        _stop.Dispose();
    }
}
