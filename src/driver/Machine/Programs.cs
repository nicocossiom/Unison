using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unison.Protocol;

namespace Unison.Machine;

/// <summary>Whether this process runs as administrator.</summary>
public static class Elevation
{
    /// <summary>Whether this process runs as administrator: elevated, or with UAC off for an administrator.</summary>
    public static bool IsElevated
    {
        get
        {
            try
            {
                return IsUserAnAdmin();
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
        }
    }

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsUserAnAdmin();
}

/// <summary>Starts programs for hosts and drivers: with or without elevation, their console kept in a file.</summary>
public static class Programs
{
    /// <summary>
    /// Starts a program. When it must run as administrator and this process does not, Windows elevates it (asking the
    /// person at the computer unless the account elevates without asking): then neither its environment nor its console
    /// can be given, and the log is null.
    /// </summary>
    /// <param name="executable">Its full path.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="workingDirectory">Where it runs; the executable's folder when null.</param>
    /// <param name="environment">Environment variables set for it.</param>
    /// <param name="elevated">Whether it runs as administrator.</param>
    /// <param name="log">A file to keep what it writes to its console in, each line stamped; none when null.</param>
    /// <param name="windows">How its windows are shown (<see cref="AppWindows"/>).</param>
    /// <param name="minimized">In the background, whether its first window starts minimized: for a program a test drives
    /// over its own port, whose window would otherwise show over the window in front.</param>
    /// <returns>The process, and the file its console is kept in.</returns>
    public static (Process Process, string? Log) Start(
        string executable,
        IEnumerable<string> arguments,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        bool elevated,
        string? log,
        AppWindows windows = AppWindows.Background,
        bool minimized = false
    ) => Start(executable, arguments, workingDirectory, environment, elevated, log, windows, minimized, null);

    internal static (Process Process, string? Log) Start(
        string executable,
        IEnumerable<string> arguments,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        bool elevated,
        string? log,
        AppWindows windows,
        bool minimized,
        HiddenDesktop? desktop
    )
    {
        string folder = workingDirectory ?? Path.GetDirectoryName(executable)!;
        string line = CommandLine(arguments);
        if (elevated && !Elevation.IsElevated)
        {
            if (windows == AppWindows.Headless)
                throw new InvalidOperationException("Headless launch cannot prompt for elevation. Start the host or driver as administrator.");
            if ((environment ?? new Dictionary<string, string>()).Count > 0)
                throw new InvalidOperationException(
                    $"{Path.GetFileName(executable)} cannot be given environment variables when Windows elevates it: run the host as administrator."
                );
            ProcessStartInfo elevate = new(executable, line)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = folder,
            };
            try
            {
                return (Process.Start(elevate) ?? throw new InvalidOperationException($"{executable} did not start."), null);
            }
            catch (System.ComponentModel.Win32Exception refused) when (refused.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException($"Running {Path.GetFileName(executable)} as administrator was refused.", refused);
            }
        }
        // Not disposed here: its output is read for as long as it runs.
        Action<string?>? output = log is null ? null : Stamped(log);
        try
        {
            return (Launch(executable, line, folder, environment, windows, output, minimized, desktop), log);
        }
        catch
        {
            // The file is closed when its output ends, which it will not now.
            output?.Invoke(null);
            throw;
        }
    }

    /// <summary>
    /// The environment of an app launched with its endpoint: the variables given, and the ones that switch the endpoint on
    /// (<see cref="ProtocolInfo.EnabledVariable"/>) and say how its windows show (<see cref="ProtocolInfo.WindowsVariable"/>).
    /// The programs the app starts inherit them, so they have an endpoint too. None when Windows elevates the app, which
    /// then gets no environment of its own.
    /// </summary>
    /// <param name="environment">The variables given for it; they win.</param>
    /// <param name="windows">How its windows are shown.</param>
    /// <param name="elevated">Whether it runs as administrator.</param>
    public static IReadOnlyDictionary<string, string>? AutomatedEnvironment(
        IReadOnlyDictionary<string, string>? environment,
        AppWindows windows,
        bool elevated
    )
    {
        if (elevated && !Elevation.IsElevated)
            return environment;
        Dictionary<string, string> all = new(StringComparer.OrdinalIgnoreCase)
        {
            [ProtocolInfo.EnabledVariable] = "1",
            [ProtocolInfo.WindowsVariable] = windows.ToString().ToLowerInvariant(),
        };
        foreach (KeyValuePair<string, string> variable in environment ?? new Dictionary<string, string>())
            all[variable.Key] = variable.Value;
        return all;
    }

    /// <summary>
    /// Starts a program as the user who runs this process. In <see cref="AppWindows.Background"/> on Windows it starts
    /// without activation: its first window shows without taking the keyboard (the show-window choice Windows hands a
    /// program at its start, which apps follow), and a console it would open is not shown. In
    /// <see cref="AppWindows.Front"/> it starts as any program does.
    /// </summary>
    /// <param name="executable">Its full path.</param>
    /// <param name="arguments">Its command line after the executable.</param>
    /// <param name="folder">Where it runs.</param>
    /// <param name="environment">Environment variables set for it, beside this process's.</param>
    /// <param name="windows">How its windows are shown.</param>
    /// <param name="output">
    /// Each line it writes to its console (output and errors), then null once, when both have ended; not read when null.
    /// </param>
    /// <param name="minimized">In the background, whether its first window starts minimized.</param>
    public static Process Launch(
        string executable,
        string arguments,
        string folder,
        IReadOnlyDictionary<string, string>? environment,
        AppWindows windows,
        Action<string?>? output,
        bool minimized = false
    ) => Launch(executable, arguments, folder, environment, windows, output, minimized, null);

    internal static Process Launch(
        string executable,
        string arguments,
        string folder,
        IReadOnlyDictionary<string, string>? environment,
        AppWindows windows,
        Action<string?>? output,
        bool minimized,
        HiddenDesktop? desktop
    )
    {
        if (windows == AppWindows.Headless)
        {
            if (desktop is null)
                throw new InvalidOperationException("Use a driver session or Host to own the desktop for headless launches.");
            return desktop.Launch(name => BackgroundStart.Launch(executable, arguments, folder, environment, output, false, name));
        }
        if (windows == AppWindows.Background && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return BackgroundStart.Launch(executable, arguments, folder, environment, output, minimized, null);
        ProcessStartInfo start = new(executable, arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = folder,
            RedirectStandardOutput = output is not null,
            RedirectStandardError = output is not null,
        };
        foreach (KeyValuePair<string, string> variable in environment ?? new Dictionary<string, string>())
            start.EnvironmentVariables[variable.Key] = variable.Value;
        Process process = Process.Start(start) ?? throw new InvalidOperationException($"{executable} did not start.");
        if (output is not null)
        {
            object gate = new();
            int open = 2;
            void Line(string? text)
            {
                lock (gate)
                {
                    if (text is not null)
                        output(text);
                    else if (--open == 0)
                        output(null);
                }
            }
            process.OutputDataReceived += (_, e) => Line(e.Data);
            process.ErrorDataReceived += (_, e) => Line(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        return process;
    }

    /// <summary>Writes a program's console lines into a file, each stamped, and closes it when they end.</summary>
    private static Action<string?> Stamped(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        StreamWriter writer = new(
            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            new UTF8Encoding(false)
        )
        {
            AutoFlush = true,
        };
        return text =>
        {
            if (text is null)
                writer.Dispose();
            else
                writer.WriteLine($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} {text}");
        };
    }

    /// <summary>Waits until something listens on a TCP port of this computer, failing when the process ends first.</summary>
    public static async Task WaitForPortAsync(
        Process process,
        string executable,
        int port,
        TimeSpan timeout,
        CancellationToken cancellation
    )
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            using (TcpClient client = new())
            {
                try
                {
                    await client.ConnectAsync("127.0.0.1", port).ConfigureAwait(false);
                    return;
                }
                catch (SocketException)
                {
                    // Not listening yet.
                }
            }
            if (Exited(process))
                throw new InvalidOperationException(
                    $"{Path.GetFileName(executable)} ended before it listened on port {port.ToString(CultureInfo.InvariantCulture)}."
                );
            if (clock.Elapsed > timeout)
                throw new TimeoutException(
                    $"{Path.GetFileName(executable)} did not listen on port {port.ToString(CultureInfo.InvariantCulture)} within {timeout.TotalSeconds:0} s."
                );
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
    }

    private static bool Exited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // An elevated process cannot be read by one that is not: taken as running.
            return false;
        }
    }

    /// <summary>Arguments as one command line, each quoted when it needs to be.</summary>
    public static string CommandLine(IEnumerable<string> arguments) => string.Join(" ", arguments.Select(Quote));

    /// <summary>
    /// One argument as Windows reads it back (<c>CommandLineToArgvW</c>): in quotes when it has a space, a tab or a quote;
    /// backslashes only count, doubled, before a quote and before the closing quote.
    /// </summary>
    private static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
            return argument;
        StringBuilder quoted = new("\"");
        for (int at = 0; ; at++)
        {
            int backslashes = 0;
            while (at < argument.Length && argument[at] == '\\')
            {
                at++;
                backslashes++;
            }
            if (at == argument.Length)
            {
                quoted.Append('\\', backslashes * 2);
                break;
            }
            if (argument[at] == '"')
                quoted.Append('\\', backslashes * 2 + 1).Append('"');
            else
                quoted.Append('\\', backslashes).Append(argument[at]);
        }
        return quoted.Append('"').ToString();
    }
}
