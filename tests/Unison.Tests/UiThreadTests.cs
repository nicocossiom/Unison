using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Endpoint;
using Unison.Endpoint.WinForms;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

/// <summary>How actions run on the UI thread: what they throw, and what happens when the caller stops waiting.</summary>
[Trait("Speed", "Fast")]
public sealed class UiThreadTests : IDisposable
{
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private UiThread? _ui;
    private bool _exited;

    public UiThreadTests()
    {
        _thread = new Thread(() =>
        {
            _ui = new UiThread();
            _ready.Set();
            Application.Run();
            _ui.Dispose();
        })
        {
            IsBackground = true,
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        Assert.True(_ready.Wait(TimeSpan.FromSeconds(10)));
    }

    private UiThread Ui => _ui!;

    public void Dispose()
    {
        if (!_exited)
            Ui.Post(Application.ExitThread);
        _thread.Join(TimeSpan.FromSeconds(10));
        _ready.Dispose();
    }

    private Task<ActionResult> RunAsync(Func<Task?> action, CancellationToken cancellation = default, Action? prepared = null) =>
        Ui.RunAsync(
            () =>
            {
                prepared?.Invoke();
                return action;
            },
            () => [],
            _ => "",
            cancellation
        );

    [Fact]
    public async Task A_new_capture_yields_to_already_posted_window_messages()
    {
        TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui.Post(() =>
        {
            var control = new Control();
            _ = control.Handle;
            bool processed = false;
            control.BeginInvoke(new Action(() => processed = true));
            Ui.Post(() =>
            {
                result.TrySetResult(processed);
                control.Dispose();
            });
        });
        Assert.True(await result.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Actions_report_results_errors_and_cancellation()
    {
        ActionResult done = await RunAsync(() => null);
        Assert.True(done.Completed);

        AutomationException automationFailure = await Assert.ThrowsAsync<AutomationException>(() =>
            RunAsync(() => throw new AutomationException(ErrorCodes.NotSupported, "Not supported."))
        );
        Assert.Equal(ErrorCodes.NotSupported, automationFailure.Code);
        Assert.Equal("Not supported.", automationFailure.Message);

        AutomationException appFailure = await Assert.ThrowsAsync<AutomationException>(() =>
            RunAsync(() => throw new InvalidOperationException("Broken."))
        );
        Assert.Equal(ErrorCodes.AppError, appFailure.Code);

        AutomationException canceledFailure = await Assert.ThrowsAsync<AutomationException>(() =>
            RunAsync(() => Task.FromCanceled(new CancellationToken(true)))
        );
        Assert.Equal(ErrorCodes.AppError, canceledFailure.Code);

        // An action canceled before it starts never runs.
        using ManualResetEventSlim busy = new();
        using ManualResetEventSlim release = new();
        Ui.Post(() =>
        {
            busy.Set();
            release.Wait();
        });
        Assert.True(busy.Wait(TimeSpan.FromSeconds(10)));
        int prepared = 0;
        using CancellationTokenSource beforeStart = new();
        Task<ActionResult> queued = RunAsync(() => null, beforeStart.Token, () => Interlocked.Increment(ref prepared));
        await beforeStart.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        release.Set();
        await Ui.InvokeAsync(() => { });
        Assert.Equal(0, prepared);

        // A caller that cancels while an action is running gets the cancellation.
        using CancellationTokenSource duringRun = new();
        using ManualResetEventSlim started = new();
        TaskCompletionSource never = new();
        Task<ActionResult> running = RunAsync(
            () =>
            {
                started.Set();
                return never.Task;
            },
            duringRun.Token
        );
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        await duringRun.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task An_action_after_a_failed_post_does_not_run()
    {
        _exited = true;
        await Ui.InvokeAsync(() =>
        {
            Ui.Dispose();
            Application.ExitThread();
        });
        int prepared = 0;
        AutomationException failure = await Assert.ThrowsAsync<AutomationException>(() =>
            RunAsync(() => null, default, () => Interlocked.Increment(ref prepared))
        );
        Assert.Equal(ErrorCodes.NotReady, failure.Code);
        Assert.Equal(0, prepared);
    }

    [Fact]
    public void A_negated_wait_for_dialogs_says_what_it_waits_for()
    {
        Assert.Equal("a dialog", UiAutomationService.Say(new WaitCondition(null, WaitState.Dialog)));
        Assert.Equal("no dialog \"Save\"", UiAutomationService.Say(new WaitCondition(null, WaitState.Dialog, "Save", Negated: true)));
        Assert.Equal("no dialog", UiAutomationService.Say(new WaitCondition(null, WaitState.NoDialog)));
        Assert.Equal("a dialog", UiAutomationService.Say(new WaitCondition(null, WaitState.NoDialog, Negated: true)));
    }
}
