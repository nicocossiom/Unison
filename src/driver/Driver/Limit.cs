using System;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Driver;

/// <summary>
/// A time limit for a call to a computer that may no longer answer. A JSON-RPC call that is cancelled still waits for its
/// answer, which never comes from a computer that went away: here the caller stops waiting, and the call is left to end
/// when its connection does.
/// </summary>
internal static class Limit
{
    /// <summary>Runs a call, giving up on it after a time; <see cref="TimeoutException"/> when it ran out.</summary>
    public static async Task RunAsync(Func<CancellationToken, Task> call, TimeSpan limit, CancellationToken cancellation = default)
    {
        await RunAsync(
                async token =>
                {
                    await call(token).ConfigureAwait(false);
                    return 0;
                },
                limit,
                cancellation
            )
            .ConfigureAwait(false);
    }

    /// <summary>Runs a call, giving up on it after a time; <see cref="TimeoutException"/> when it ran out.</summary>
    public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, TimeSpan limit, CancellationToken cancellation = default)
    {
        using CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using CancellationTokenSource timer = new();
        Task<T> task = call(source.Token);
        Task finished = await Task.WhenAny(task, Task.Delay(limit, timer.Token)).ConfigureAwait(false);
        timer.Cancel();
        if (finished == task)
            return await task.ConfigureAwait(false);
        source.Cancel();
        // Nobody awaits it any more: its failure, when the connection ends, is not left unobserved.
        _ = task.ContinueWith(
            ended => _ = ended.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        cancellation.ThrowIfCancellationRequested();
        throw new TimeoutException($"No answer within {limit.TotalSeconds:0} s.");
    }
}
