using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Client;

/// <summary>
/// The server of one person on their own computer: the server program, reached only from this computer, started by the
/// Studio or the command line when one of them needs it and gone once it has been idle a while. Closing the Studio leaves
/// its runs going; nothing runs when nothing is being tested.
/// </summary>
public static class LocalServer
{
    /// <summary>Where a person's local server keeps its suites, runs and results.</summary>
    public static string DefaultFolder { get; } = Path.Combine(AutomationHome.Folder, "local-server");

    /// <summary>How long it waits with nothing going on before it ends.</summary>
    public static TimeSpan IdleExit { get; } = TimeSpan.FromMinutes(10);

    /// <summary>The server program: in the <c>server</c> folder beside the program asking for it.</summary>
    public static string Program { get; } =
        Path.Combine(
            AppContext.BaseDirectory,
            "server",
            OperatingSystem.IsWindows() ? "Unison.Server.exe" : "Unison.Server"
        );

    /// <summary>
    /// The local server's address and certificate fingerprint: the one running, or one started now from
    /// <see cref="Program"/>.
    /// </summary>
    public static async Task<(string Address, string Fingerprint)> EnsureAsync(
        string? folder = null,
        CancellationToken cancellation = default
    )
    {
        folder = Path.GetFullPath(folder ?? DefaultFolder);
        if (await RunningAsync(folder, cancellation).ConfigureAwait(false) is { } running)
            return running;
        if (!File.Exists(Program))
            throw new FileNotFoundException($"The server program is not installed: {Program} is missing.");
        Directory.CreateDirectory(folder);
        // Started through the shell on Windows so that it inherits none of this process's handles: a pipe reading this
        // command's output would otherwise stay open as long as the server runs. Its own log is server.log.
        ProcessStartInfo start = new(Program)
        {
            UseShellExecute = OperatingSystem.IsWindows(),
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = !OperatingSystem.IsWindows(),
            WorkingDirectory = folder,
        };
        foreach (string argument in new[] { "server", "--folder", folder, "--exit-when-idle", IdleExit.TotalMinutes.ToString("0") })
            start.ArgumentList.Add(argument);
        using (Process.Start(start))
        {
            // It goes on by itself; this one only waits for its address.
        }
        DateTime until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(250, cancellation).ConfigureAwait(false);
            if (await RunningAsync(folder, cancellation).ConfigureAwait(false) is { } started)
                return started;
        }
        throw new TimeoutException($"The local server did not start within 30 s; its log is in {folder}.");
    }

    /// <summary>The server of the folder when one answers at the address it wrote.</summary>
    private static async Task<(string Address, string Fingerprint)?> RunningAsync(string folder, CancellationToken cancellation)
    {
        string written = Path.Combine(folder, "server.address");
        string[] parts;
        try
        {
            parts = File.ReadAllText(written).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (
            parts.Length < 2
            || parts[0].LastIndexOf(':') is not (> 0 and var colon)
            || !int.TryParse(parts[0][(colon + 1)..], out int port)
        )
            return null;
        using TcpClient probe = new();
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await probe.ConnectAsync(parts[0][..colon], port, limit.Token).ConfigureAwait(false);
            return (parts[0], parts[1]);
        }
        catch (Exception exception)
            when (exception is SocketException or OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return null;
        }
    }
}
