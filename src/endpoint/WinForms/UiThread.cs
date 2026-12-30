using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Protocol;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// Runs the endpoint's work on the app's UI thread, through a message-only window of its own: each piece of work is
/// queued with a message posted to that window, so the UI thread's message loop runs it, or a modal dialog's loop while
/// one is open. Callers wait asynchronously and stop waiting when cancelled: no thread is blocked while the UI thread is
/// busy. Actions are watched: an action may open a modal dialog, whose own message loop keeps the action from returning
/// until the dialog closes; the action's answer then says the dialog is open, and later calls, run by the dialog's loop,
/// find it.
/// </summary>
internal sealed class UiThread : NativeWindow, IDisposable
{
    private static readonly IntPtr MessageOnly = new(-3);
    private static readonly uint RunMessage = RegisterWindowMessage("Unison.Run");

    private readonly Queue<Action> _work = new();
    private readonly int _thread;

    /// <summary>Created on the UI thread.</summary>
    public UiThread()
    {
        _thread = Environment.CurrentManagedThreadId;
        CreateHandle(new CreateParams { Parent = MessageOnly });
    }

    /// <summary>Errors of actions that threw after their answer was sent (a dialog had opened meanwhile), and of posted work.</summary>
    public event Action<Exception>? LateFailure;

    /// <summary>Whether the caller is on the UI thread.</summary>
    public bool IsCurrent => Environment.CurrentManagedThreadId == _thread;

    public void Dispose() => DestroyHandle();

    /// <summary>Runs on the UI thread without waiting; what it throws is reported as a late failure.</summary>
    public void Post(Action work) => TryPost(work);

    /// <summary>Runs on the UI thread and gives its result; stops waiting when cancelled, and the work does not start then.</summary>
    public Task<T> InvokeAsync<T>(Func<T> work, CancellationToken cancellation = default)
    {
        if (IsCurrent)
        {
            try
            {
                return Task.FromResult(work());
            }
#pragma warning disable CA1031 // Given to the caller, as an invoke would.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                return Task.FromException<T>(exception);
            }
        }
        TaskCompletionSource<T> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration stop = cancellation.Register(() => done.TrySetCanceled(cancellation));
        bool posted = TryPost(() =>
        {
            stop.Dispose();
            if (done.Task.IsCompleted)
                return;
            try
            {
                done.TrySetResult(work());
            }
#pragma warning disable CA1031 // Given to the caller.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                done.TrySetException(exception);
            }
        });
        if (!posted)
        {
            stop.Dispose();
            done.TrySetException(AutomationException.NotReady("The app's UI thread no longer takes work."));
        }
        return done.Task;
    }

    /// <summary>As <see cref="InvokeAsync{T}(Func{T}, CancellationToken)"/>, for work with no result.</summary>
    public Task InvokeAsync(Action work, CancellationToken cancellation = default) =>
        InvokeAsync(
            () =>
            {
                work();
                return true;
            },
            cancellation
        );

    /// <summary>Queues work with a message of its own: a modal loop that earlier work starts runs it as its message comes.</summary>
    private bool TryPost(Action work)
    {
        // Pair each successful post with exactly one item. The UI thread takes the
        // same lock before reading, so it cannot see a message before its item.
        lock (_work)
        {
            if (Handle == IntPtr.Zero || !PostMessage(Handle, RunMessage, IntPtr.Zero, IntPtr.Zero))
                return false;
            _work.Enqueue(work);
            return true;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if ((uint)m.Msg != RunMessage)
        {
            base.WndProc(ref m);
            return;
        }
        // Return to the Windows message pump between requests. A continuous
        // stream of capture calls must not starve posted keystrokes or paints.
        Action work;
        lock (_work)
        {
            if (_work.Count == 0)
                return;
            work = _work.Dequeue();
        }
        try
        {
            work();
        }
#pragma warning disable CA1031 // An exception must not cross into the app's message loop.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LateFailure?.Invoke(exception);
        }
    }

    /// <summary>
    /// Runs an action on the UI thread in one turn with its preparation (finding its target, checking it is ready):
    /// <paramref name="prepare"/> gives the action, which may go on after it returns (input it posted, handled later: the
    /// task it returns). Waits until the action is done or a modal dialog it opened is shown; throws what the preparation
    /// or the action threw.
    /// </summary>
    /// <param name="prepare">On the UI thread: the action, or an exception (a target not found or not ready).</param>
    /// <param name="dialogs">On the UI thread: the dialogs open now.</param>
    /// <param name="titleOf">On the UI thread: a dialog's title.</param>
    /// <param name="cancellation">Stops waiting; an action not started yet does not start.</param>
    public async Task<ActionResult> RunAsync(
        Func<Func<Task?>> prepare,
        Func<HashSet<IntPtr>> dialogs,
        Func<IntPtr, string> titleOf,
        CancellationToken cancellation
    )
    {
        TaskCompletionSource<HashSet<IntPtr>> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Exception?> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Who decides first whether the action starts: the UI thread (starting) or the caller (giving up, or the post failing).
        const int Waiting = 0;
        const int Starting = 1;
        const int GivenUp = 2;
        int turn = Waiting;
        int answered = 0;
        IDisposable? held = null;
        void Release() => Interlocked.Exchange(ref held, null)?.Dispose();
        void Finished(Exception? failure)
        {
            Release();
            if (failure is not null && Volatile.Read(ref answered) != 0)
                LateFailure?.Invoke(failure);
            done.TrySetResult(failure);
        }
        bool posted = TryPost(() =>
        {
            if (Interlocked.CompareExchange(ref turn, Starting, Waiting) != Waiting)
                return;
            if (cancellation.IsCancellationRequested)
            {
                started.TrySetCanceled(cancellation);
                return;
            }
            Func<Task?> action;
            HashSet<IntPtr> before;
            try
            {
                action = prepare();
                before = dialogs();
                // Held before the caller goes on, so that a caller that stops waiting finds it to release.
                Interlocked.Exchange(ref held, ForegroundLock.Hold())?.Dispose();
            }
#pragma warning disable CA1031 // Given to the caller: the action did not start.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                Release();
                started.TrySetException(exception);
                return;
            }
            started.TrySetResult(before);
            try
            {
                Task? rest = action();
                if (rest is null)
                    Finished(null);
                else
                    rest.ContinueWith(
                        task => Finished(task.IsCanceled ? new TaskCanceledException(task) : task.Exception?.GetBaseException()),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
            }
#pragma warning disable CA1031 // Whatever the app throws is the action's answer, or reported later.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                Finished(exception);
            }
        });
        // The message could not be posted: the work stays queued for the next message, and must not run then.
        if (!posted && Interlocked.CompareExchange(ref turn, GivenUp, Waiting) == Waiting)
            throw AutomationException.NotReady("The app's UI thread no longer takes work.");
        HashSet<IntPtr> opened;
        using (
            cancellation.Register(() =>
            {
                if (Interlocked.CompareExchange(ref turn, GivenUp, Waiting) == Waiting)
                    started.TrySetCanceled(cancellation);
            })
        )
        {
            // Once the UI thread has started the action this is not given up: that turn is short.
            opened = await started.Task.ConfigureAwait(false);
        }
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                bool finished = done.Task.IsCompleted;
                if (!finished)
                    finished = await Task.WhenAny(done.Task, Task.Delay(20, cancellation)).ConfigureAwait(false) == done.Task;
                if (finished && await done.Task.ConfigureAwait(false) is { } failure)
                {
                    if (failure is AutomationException automation)
                        throw new AutomationException(automation.Code, automation.Message);
                    throw new AutomationException(ErrorCodes.AppError, $"The app threw {failure.GetType().Name}: {failure.Message}");
                }
                // While a modal dialog is open the UI thread runs its loop, so this is answered. Looked at after what the
                // action posted has run: a dialog opened by input the action posted may be open when it is done.
                string? shown = await InvokeAsync(
                        () =>
                        {
                            foreach (IntPtr dialog in dialogs())
                            {
                                if (!opened.Contains(dialog))
                                    return titleOf(dialog);
                            }
                            return null;
                        },
                        cancellation
                    )
                    .ConfigureAwait(false);
                if (shown is not null)
                {
                    Volatile.Write(ref answered, 1);
                    Release();
                    return new ActionResult(false, shown);
                }
                if (finished)
                    return new ActionResult(true, null);
            }
        }
        finally
        {
            // Not left held when the caller stops waiting; the action, when it ends, finds it released.
            if (!done.Task.IsCompleted)
                Release();
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
