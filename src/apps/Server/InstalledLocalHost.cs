using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Microsoft.Win32;

namespace Unison.Server;

/// <summary>A run's reservation on the installed host. The owner connection releases it even if the server exits.</summary>
internal sealed class InstalledLocalHost(AutomationSession session, Computer computer, PreparedComputer ready) : IAsyncDisposable
{
    private const string InstallId = "Unison.Host";
    private const string ProcessName = "Unison.Host";

    public PreparedComputer Ready { get; } = ready;
    public string RunCredentials => $"{Ready.Address};{Ready.Key}";

    [SupportedOSPlatform("windows")]
    internal static string? FindExecutable()
    {
        string? Find(string suffix)
        {
            string id = InstallId + suffix;
            using RegistryKey? registration = Registry.CurrentUser.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{id}"
            );
            string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), id);
            string root = registration?.GetValue("InstallLocation") is string { Length: > 0 } location ? location : fallback;
            string executable = Path.Combine(root, "current", ProcessName + suffix + ".exe");
            return File.Exists(executable) ? executable : null;
        }

        string? modern = Find(".Avalonia");
        string? forms = Find("");
        if (modern is null || forms is null)
            return modern ?? forms;
        using Process server = Process.GetCurrentProcess();
        return IsRunning(forms, server.SessionId) && !IsRunning(modern, server.SessionId) ? forms : modern;
    }

    [SupportedOSPlatform("windows")]
    public static async Task<InstalledLocalHost?> TryPrepareAsync(
        string? configuredKey,
        IReadOnlyList<AppDeployment> apps,
        string runFolder,
        Action<string> progress,
        CancellationToken cancellation,
        Func<string?>? findExecutable = null
    )
    {
        // A server kept apart from the person's own data (a Studio under test) leaves their installed host alone.
        string? executable = AutomationHome.IsOwn ? (findExecutable ?? FindExecutable)() : null;
        if (executable is null)
            return null;
        using Process server = Process.GetCurrentProcess();
        int desktopSession = server.SessionId;
        if (desktopSession == 0 || !Environment.UserInteractive)
            throw new InvalidOperationException("Run the server on the signed-in desktop to use the installed Unison Host.");

        string settings = Path.Combine(Path.GetDirectoryName(HostProtocol.FingerprintFile(HostProtocol.DefaultPort))!, "host.json");
        return await PrepareAsync(executable, settings, desktopSession, configuredKey, apps, runFolder, progress, cancellation)
            .ConfigureAwait(false);
    }

    internal static async Task<InstalledLocalHost> PrepareAsync(
        string executable,
        string settings,
        int desktopSession,
        string? configuredKey,
        IReadOnlyList<AppDeployment> apps,
        string runFolder,
        Action<string> progress,
        CancellationToken cancellation,
        Func<ProcessStartInfo, Process?>? start = null
    )
    {
        if (!File.Exists(executable))
            throw new FileNotFoundException("The installed Unison Host executable could not be found.", executable);
        (int port, string key) = ConnectionSettings(settings, configuredKey);
        string address = $"127.0.0.1:{port}";
        string fingerprintFile = HostProtocol.FingerprintFile(port);
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        startup.CancelAfter(TimeSpan.FromSeconds(30));
        string? fingerprint;
        Process? started = null;
        try
        {
            bool portOpen = await PortOpenAsync(port, startup.Token).ConfigureAwait(false);
            bool running = IsRunning(executable, desktopSession);
            progress(
                running || portOpen ? "Connecting to the installed Unison Host…" : "Starting the installed Unison Host…"
            );
            string? oldFingerprint = null;
            if (!running && !portOpen)
            {
                cancellation.ThrowIfCancellationRequested();
                oldFingerprint = File.Exists(fingerprintFile) ? File.ReadAllText(fingerprintFile).Trim() : null;
                started =
                    (start ?? Process.Start)(
                        new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false }
                    ) ?? throw new InvalidOperationException("The installed Unison Host did not start.");
            }
            while (true)
            {
                if (started is { HasExited: true })
                    throw new InvalidOperationException(
                        $"The installed Unison Host exited with code {started.ExitCode}. See host.log."
                    );
                if (await PortOpenAsync(port, startup.Token).ConfigureAwait(false))
                {
                    fingerprint = File.Exists(fingerprintFile) ? File.ReadAllText(fingerprintFile).Trim() : null;
                    if (fingerprint is { Length: 64 } && fingerprint != oldFingerprint && fingerprint.All(Uri.IsHexDigit))
                        break;
                    if (started is null && !running)
                        throw new InvalidOperationException(
                            $"Port {port} is in use but the installed host's certificate fingerprint is unavailable."
                        );
                }
                await Task.Delay(100, startup.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The installed Unison Host did not become ready on port {port} within 30 seconds. See host.log."
            );
        }
        finally
        {
            started?.Dispose();
        }

        string token = Guid.NewGuid().ToString("N");
        AutomationSession session = AppView.Session();
        Computer? computer = null;
        using CancellationTokenSource connection = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        connection.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            computer = await Computer
                .ConnectAsync(session, address, key, fingerprint, connection.Token, request: $"{HostProtocol.LocalRunOwner} {token}")
                .ConfigureAwait(false);
            if (
                computer.Info?.DesktopSession != desktopSession
                || computer.Info.Screens.Count == 0
                || !string.Equals(computer.Info.User, Environment.UserName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(computer.Info.HostExecutable, executable, StringComparison.OrdinalIgnoreCase)
            )
                throw new InvalidOperationException("The installed Unison Host does not serve this signed-in desktop.");
            await computer
                .LocalRun()
                .ConfigureAsync(
                    Path.Combine(runFolder, "this-files"),
                    [
                        .. apps.Select(app => new CatalogueApp(
                            app.Name,
                            Path.GetFullPath(Path.Combine(app.Folder, app.Executable)),
                            app.Arguments
                        )),
                    ],
                    connection.Token
                )
                .ConfigureAwait(false);
            return new InstalledLocalHost(
                session,
                computer,
                new PreparedComputer(ServerSetup.This, address, token, fingerprint, true, null, Installed: true)
            );
        }
        catch (Exception exception)
        {
            if (computer is not null)
                await computer.DisposeAsync().ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            string reason =
                exception.Message.Contains("a line the host does not know", StringComparison.Ordinal)
                    ? "This version of Unison Host does not support desktop reservations. Update the installed host."
                : connection.IsCancellationRequested ? "The host did not complete authentication and reservation within 15 seconds."
                : exception.Message;
            throw new InvalidOperationException($"The installed Unison Host could not be reserved: {reason}", exception);
        }
    }

    private static (int Port, string Key) ConnectionSettings(string settings, string? configuredKey)
    {
        if (!File.Exists(settings))
            return (HostProtocol.DefaultPort, configuredKey ?? "");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(settings));
        int port = HostProtocol.DefaultPort;
        string? key = configuredKey;
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (property.Name.Equals("port", StringComparison.OrdinalIgnoreCase))
                port = property.Value.GetInt32();
            if (configuredKey is null && property.Name.Equals("key", StringComparison.OrdinalIgnoreCase))
                key = property.Value.GetString();
        }
        if (port is < 1 or > 65535)
            throw new InvalidOperationException($"The installed Unison Host has an invalid port in {settings}.");
        return (port, key ?? "");
    }

    private static bool IsRunning(string executable, int desktopSession)
    {
        bool running = false;
        foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId != desktopSession)
                        continue;
                    try
                    {
                        running |= string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase);
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // An elevated host on this desktop can deny access to its executable path.
                        running = true;
                    }
                }
                catch (InvalidOperationException)
                {
                    // It has just exited.
                }
            }
        }
        return running;
    }

    private static async Task<bool> PortOpenAsync(int port, CancellationToken cancellation)
    {
        using TcpClient probe = new();
        try
        {
            await probe.ConnectAsync(IPAddress.Loopback, port, cancellation).ConfigureAwait(false);
            return true;
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(30));
        try
        {
            await computer.LocalRun().FinishAsync(limit.Token).ConfigureAwait(false);
        }
        finally
        {
            await computer.DisposeAsync().ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }
}
