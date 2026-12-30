using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Unison.Protocol;

namespace Unison.Endpoint;

/// <summary>
/// What a process asks of its endpoint, from its command line and its environment: on with <c>--automation-port N</c>, or
/// on any free port with the <see cref="ProtocolInfo.EnabledVariable"/> variable; how it acts and shows its windows from
/// the start. The command line wins over the environment.
/// </summary>
internal sealed record AutomationRequest(int Port, string? PortFile, InputMode? Input, RunSpeed? Speed, AppWindows Windows)
{
    /// <summary>This process's request; null when it asks for no endpoint.</summary>
    public static AutomationRequest? Read() => Read(Environment.GetCommandLineArgs(), Environment.GetEnvironmentVariable);

    /// <summary>The request of a command line and an environment; null when they ask for no endpoint.</summary>
    public static AutomationRequest? Read(IReadOnlyList<string> args, Func<string, string?> variable)
    {
        string? port = Option(args, ProtocolInfo.PortOption);
        if (port is null && !ProtocolInfo.Enables(variable(ProtocolInfo.EnabledVariable)))
            return null;
        InputMode? input = Option(args, ProtocolInfo.InputOption) is { } mode
            ? Enum.TryParse(mode, true, out InputMode parsed) && Enum.IsDefined(typeof(InputMode), parsed)
                ? parsed
                : throw new ArgumentException($"{ProtocolInfo.InputOption} takes direct or messages, not \"{mode}\".")
            : null;
        RunSpeed? speed = Option(args, ProtocolInfo.SpeedOption) is { } named
            ? Pace.Parse(named)
                ?? throw new ArgumentException($"{ProtocolInfo.SpeedOption} takes full, watchable or slow, not \"{named}\".")
            : null;
        string? windows = Option(args, ProtocolInfo.WindowsOption) ?? Blank(variable(ProtocolInfo.WindowsVariable));
        return new AutomationRequest(
            port is null ? 0 : int.Parse(port, NumberStyles.None, CultureInfo.InvariantCulture),
            Option(args, ProtocolInfo.PortFileOption),
            input,
            speed,
            Behind.Parse(windows) ?? AppWindows.Front
        );
    }

    /// <summary>
    /// Makes the programs this process starts ask for an endpoint too, when it was asked for by the command line alone
    /// (an app started as administrator gets no environment from its launcher): they inherit <see cref="ProtocolInfo.EnabledVariable"/>
    /// and <see cref="ProtocolInfo.WindowsVariable"/> from this process. A variable already set, even to off, stays as it is.
    /// </summary>
    public void PassToChildren()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ProtocolInfo.EnabledVariable)))
            Environment.SetEnvironmentVariable(ProtocolInfo.EnabledVariable, "1");
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ProtocolInfo.WindowsVariable)))
            Environment.SetEnvironmentVariable(ProtocolInfo.WindowsVariable, Windows.ToString().ToLowerInvariant());
    }

    /// <summary>Waits until a debugger attaches when the command line has <c>--wait-for-debugger</c>.</summary>
    public static void WaitForDebugger()
    {
        if (Array.IndexOf(Environment.GetCommandLineArgs(), ProtocolInfo.WaitForDebuggerOption) < 0)
            return;
        while (!System.Diagnostics.Debugger.IsAttached)
            Thread.Sleep(100);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();

    private static string? Option(IReadOnlyList<string> args, string name)
    {
        for (int at = 0; at + 1 < args.Count; at++)
        {
            if (args[at] == name)
                return args[at + 1];
        }
        return null;
    }
}
