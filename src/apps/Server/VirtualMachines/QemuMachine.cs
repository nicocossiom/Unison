using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// One machine, kept running across its own restarts. QEMU is told to exit when the guest restarts and is started again
/// on the same disk: with WHPX, a guest reset inside one QEMU process stops the virtual processor ("Unexpected VP exit
/// code 4") until QEMU handles processor reset. QEMU is run with restarts treated as power-offs and power-offs pausing
/// it; the reason in its SHUTDOWN event ("guest-reset") tells a restart from a power-off, and on a restart QEMU is told
/// to quit.
/// </summary>
internal sealed class QemuMachine : IAsyncDisposable
{
    private readonly string _program;
    private readonly List<string> _arguments;
    private readonly string _log;
    private readonly int _qmpPort;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private Process? _process;
    private Qmp? _monitor;
    private bool _stopped;

    private QemuMachine(string program, IEnumerable<string> arguments, string log, int qmpPort)
    {
        _program = program;
        _arguments = [.. arguments, "-action", "reboot=shutdown,shutdown=pause"];
        _log = log;
        _qmpPort = qmpPort;
    }

    /// <summary>How many times the guest restarted.</summary>
    public int Restarts { get; private set; }

    /// <summary>Starts a machine; fails at once when QEMU refuses to start.</summary>
    public static async Task<QemuMachine> StartAsync(
        string program,
        IEnumerable<string> arguments,
        string log,
        int qmpPort,
        CancellationToken cancellation
    )
    {
        QemuMachine machine = new(program, arguments, log, qmpPort);
        await machine.LaunchAsync(cancellation).ConfigureAwait(false);
        _ = Task.Run(machine.SuperviseAsync);
        return machine;
    }

    private async Task LaunchAsync(CancellationToken cancellation)
    {
        (_process, _monitor) = await Qemu.StartAsync(_program, _arguments, _log, _qmpPort, cancellation).ConfigureAwait(false);
    }

    /// <summary>Starts QEMU again whenever the guest's restart made it exit.</summary>
    private async Task SuperviseAsync()
    {
        while (true)
        {
            Process? process = _process;
            if (process is null)
                return;
            // Asking for the status notices a restart and makes QEMU quit.
            while (!process.HasExited)
            {
                await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
                if (!process.HasExited)
                    await StatusAsync(CancellationToken.None).ConfigureAwait(false);
            }
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_stopped)
                    return;
                _monitor?.Dispose();
                process.Dispose();
                Restarts++;
                File.AppendAllText(
                    _log,
                    $"{DateTime.Now:HH:mm:ss} the guest restarted: starting QEMU again ({Restarts}){Environment.NewLine}"
                );
                try
                {
                    await LaunchAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                    when (exception is InvalidOperationException or IOException or SocketException or OperationCanceledException)
                {
                    _process = null;
                    _monitor = null;
                    File.AppendAllText(_log, $"could not start QEMU again: {exception.Message}{Environment.NewLine}");
                    return;
                }
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    /// <summary>What the machine is doing: running, powered off, or stopped by an error; null while QEMU restarts.</summary>
    public async Task<string?> StatusAsync(CancellationToken cancellation)
    {
        await _lock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_monitor is null)
                return _stopped ? "stopped" : "gone";
            try
            {
                string? status = (await _monitor.ExecuteAsync("query-status", null, cancellation).ConfigureAwait(false))?[
                    "status"
                ]?.GetValue<string>();
                if (status != "shutdown" || _monitor.ShutdownReason != "guest-reset")
                    return status;
                // A restart: QEMU paused like for a power-off. Quit it, so that it starts again.
                await _monitor.ExecuteAsync("quit", null, cancellation).ConfigureAwait(false);
                return null;
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
            {
                return null;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Waits until the guest powers itself off; fails if QEMU stops the machine for an error or cannot start again.</summary>
    public async Task WaitPoweredOffAsync(TimeSpan every, Func<Task>? meanwhile, CancellationToken cancellation)
    {
        while (true)
        {
            string? status = await StatusAsync(cancellation).ConfigureAwait(false);
            switch (status)
            {
                case "shutdown":
                    return;
                case "internal-error" or "guest-panicked":
                    throw new InvalidOperationException($"The machine stopped ({status}): {Qemu.Tail(_log)}");
                case "gone":
                    throw new InvalidOperationException($"QEMU could not start again: {Qemu.Tail(_log)}");
            }
            if (meanwhile is not null)
                await meanwhile().ConfigureAwait(false);
            await Task.Delay(every, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>Saves what the screen shows as a PNG.</summary>
    public async Task ScreenshotAsync(string path, CancellationToken cancellation)
    {
        await _lock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_monitor is null)
                throw new InvalidOperationException("The machine is not running.");
            await Qemu.ScreenshotAsync(_monitor, path, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Pauses the machine and writes its memory and devices to a file; it stays paused, so its disk no longer changes.
    /// Needs an accelerator that tracks changed memory (KVM; not WHPX).
    /// </summary>
    public async Task SaveStateAsync(string file, CancellationToken cancellation)
    {
        await ExecuteAsync("stop", null, cancellation).ConfigureAwait(false);
        await ExecuteAsync("migrate", new JsonObject { ["uri"] = "file:" + file }, cancellation).ConfigureAwait(false);
        while (true)
        {
            string? status = (await ExecuteAsync("query-migrate", null, cancellation).ConfigureAwait(false))?["status"]?.GetValue<string>();
            if (status == "completed")
                return;
            if (status is "failed" or "cancelled")
                throw new InvalidOperationException($"Saving the machine's state {status}: {Qemu.Tail(_log)}");
            await Task.Delay(200, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>Lets a machine started from a saved state run, once QEMU has read the state.</summary>
    public async Task ResumeAsync(CancellationToken cancellation)
    {
        while ((await ExecuteAsync("query-status", null, cancellation).ConfigureAwait(false))?["status"]?.GetValue<string>() == "inmigrate")
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        await ExecuteAsync("cont", null, cancellation).ConfigureAwait(false);
    }

    private async Task<JsonNode?> ExecuteAsync(string command, JsonObject? arguments, CancellationToken cancellation)
    {
        await _lock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_monitor is null)
                throw new InvalidOperationException("The machine is not running.");
            return await _monitor.ExecuteAsync(command, arguments, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Presses and releases a key (a QEMU key code such as "ret"); nothing happens while QEMU restarts.</summary>
    public async Task PressKeyAsync(string key, CancellationToken cancellation)
    {
        await _lock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_monitor is null)
                return;
            JsonObject arguments = new() { ["keys"] = new JsonArray(new JsonObject { ["type"] = "qcode", ["data"] = key }) };
            try
            {
                await _monitor.ExecuteAsync("send-key", arguments, cancellation).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
            {
                // It is restarting.
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Stops it for good.</summary>
    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            _stopped = true;
            if (_process is not null)
                await Qemu.StopAsync(_process, _monitor).ConfigureAwait(false);
            _process = null;
            _monitor = null;
        }
        finally
        {
            _lock.Release();
        }
    }
}
