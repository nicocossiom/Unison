using System;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>
/// A program a test started on a computer that has no automation endpoint, such as a proxy it drives over its own port
/// (<see cref="Computer.StartProgramAsync"/>). Disposing it stops it with the processes it started.
/// </summary>
public sealed class HelperProgram : IAsyncDisposable
{
    private readonly Computer _computer;
    private bool _stopped;

    internal HelperProgram(Computer computer, RunningProgram running)
    {
        _computer = computer;
        Running = running;
    }

    /// <summary>The computer it runs on.</summary>
    public Computer Computer => _computer;

    /// <summary>Its name, process and console's file on its computer.</summary>
    public RunningProgram Running { get; }

    /// <summary>Its process on its computer.</summary>
    public int ProcessId => Running.ProcessId;

    /// <summary>Waits until it ends by itself; whether it did within the time.</summary>
    public Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellation = default) =>
        _computer.WaitForProgramAsync(Running.ProcessId, timeout, cancellation);

    /// <summary>Stops it at once, with the processes it started.</summary>
    public async Task StopAsync(CancellationToken cancellation = default)
    {
        if (_stopped)
            return;
        _stopped = true;
        await _computer.StopProgramAsync(Running.ProcessId, cancellation).ConfigureAwait(false);
    }

    /// <summary>Stops it.</summary>
    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
