using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Unison.Protocol;

namespace Unison.Endpoint.Avalonia;

/// <summary>
/// Runs the endpoint's work on the app's UI thread. Reads are invoked and waited for; actions are posted and watched:
/// an action may open a dialog, and its answer then says so, and later calls find it.
/// </summary>
internal sealed class UiThread
{
    /// <summary>Errors of actions that threw after their answer was sent (a dialog had opened meanwhile).</summary>
    public event Action<Exception>? LateFailure;

    /// <summary>Runs on the UI thread and waits for it. For code that is not asynchronous itself.</summary>
    public T Invoke<T>(Func<T> work) => Dispatcher.UIThread.CheckAccess() ? work() : Dispatcher.UIThread.Invoke(work);

    /// <summary>Runs on the UI thread without waiting.</summary>
    public void Post(Action work) => Dispatcher.UIThread.Post(work);

    /// <summary>
    /// Runs on the UI thread, without blocking a thread to wait for it. Work not yet started when the token is
    /// cancelled is dropped.
    /// </summary>
    public Task<T> InvokeAsync<T>(Func<T> work, CancellationToken cancellation = default) =>
        Dispatcher.UIThread.InvokeAsync(work, DispatcherPriority.Normal, cancellation).GetTask();

    /// <summary>Runs on the UI thread, without blocking a thread to wait for it.</summary>
    public Task InvokeAsync(Action work, CancellationToken cancellation = default) =>
        Dispatcher.UIThread.InvokeAsync(work, DispatcherPriority.Normal, cancellation).GetTask();

    /// <summary>Runs asynchronous work on the UI thread and waits for its end.</summary>
    public async Task<T> InvokeAsync<T>(Func<Task<T>> work) => await Dispatcher.UIThread.InvokeAsync(work);

    /// <summary>Waits until the UI thread has done everything queued above idle priority.</summary>
    public Task SettleAsync(CancellationToken cancellation = default) =>
        Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, cancellation).GetTask();

    /// <summary>
    /// Posts an action that may go on after it returns (the task it returns), and waits until it is done or a dialog it
    /// opened is shown; throws what the action threw. The dialogs already open are noted in the same turn that starts
    /// the action.
    /// </summary>
    public async Task<ActionResult> RunAsync(
        Func<Task?> action,
        Func<HashSet<object>> dialogs,
        Func<object, string> titleOf,
        CancellationToken cancellation
    )
    {
        HashSet<object> before = [];
        TaskCompletionSource<Exception?> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Who decides first whether the action starts: the UI thread (starting) or the caller (giving up).
        const int Waiting = 0;
        const int Starting = 1;
        const int GivenUp = 2;
        int turn = Waiting;
        int gone = 0;
        int answered = 0;
        IDisposable? held = null;
        void Release() => Interlocked.Exchange(ref held, null)?.Dispose();
        void Finished(Exception? failure)
        {
            if (failure is not null && Volatile.Read(ref answered) != 0)
                LateFailure?.Invoke(failure);
            done.TrySetResult(failure);
        }
        Post(() =>
        {
            if (Interlocked.CompareExchange(ref turn, Starting, Waiting) != Waiting)
                return;
            if (cancellation.IsCancellationRequested)
            {
                done.TrySetCanceled(cancellation);
                return;
            }
            Interlocked.Exchange(ref held, ForegroundLock.Hold())?.Dispose();
            // A caller that stopped waiting while the action started has released already.
            if (Volatile.Read(ref gone) != 0)
                Release();
            try
            {
                before = dialogs();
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
        try
        {
            while (true)
            {
                bool finished = await Task.WhenAny(done.Task, Task.Delay(20, cancellation)).ConfigureAwait(false) == done.Task;
                cancellation.ThrowIfCancellationRequested();
                if (finished && await done.Task.ConfigureAwait(false) is { } failure)
                {
                    if (failure is AutomationException automation)
                        throw new AutomationException(automation.Code, automation.Message);
                    throw new AutomationException(ErrorCodes.AppError, $"The app threw {failure.GetType().Name}: {failure.Message}");
                }
                // What the action queued (a handler continuing, a window opening) runs before its answer: one turn after
                // everything above idle priority has run looks for the new dialog.
                (bool opened, string title) = await Dispatcher
                    .UIThread.InvokeAsync(
                        () =>
                        {
                            object? shown = dialogs().Except(before).FirstOrDefault();
                            return shown is null ? (false, "") : (true, titleOf(shown));
                        },
                        finished ? DispatcherPriority.ApplicationIdle : DispatcherPriority.Normal,
                        cancellation
                    )
                    .GetTask()
                    .ConfigureAwait(false);
                if (opened)
                {
                    Volatile.Write(ref answered, 1);
                    return new ActionResult(false, title);
                }
                if (finished)
                    return new ActionResult(true, null);
            }
        }
        finally
        {
            // An action not started yet does not start; one that has, finds the lock released.
            Interlocked.CompareExchange(ref turn, GivenUp, Waiting);
            Volatile.Write(ref gone, 1);
            Release();
        }
    }
}
