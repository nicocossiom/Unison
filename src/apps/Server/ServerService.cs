using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Protocol;

namespace Unison.Server;

/// <summary>
/// A shared server as a service of its computer: a Windows service under its own virtual account, or a systemd service
/// under its own system user. Both start with the computer, need nobody signed in, and keep their data in one folder.
/// <c>unison server install</c> sets one up, <c>uninstall</c> removes it and keeps the data.
/// </summary>
internal static class ServerService
{
    private const string WindowsName = "UnisonServer";
    private const string DisplayName = "Unison Server";
    private const string LinuxName = "unison";
    private const string WindowsAccount = $@"NT SERVICE\{WindowsName}";

    /// <summary>Runs a server on a folder until asked to stop or, given a time, until it has been idle that long.</summary>
    public static async Task<int> RunAsync(string folder, TimeSpan? idleExit, Action<string> said, CancellationToken stop)
    {
        // One server per folder: a file in it held open by the server alone, let go by the system when its process ends.
        FileStream only;
        try
        {
            Directory.CreateDirectory(folder);
            only = new FileStream(Path.Combine(folder, "server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            Console.Error.WriteLine($"A server already runs on {Path.GetFullPath(folder)}.");
            return 1;
        }
        try
        {
            using AutomationServer server = new(folder);
            said($"Automation server on port {server.Port}; its fingerprint: {server.Fingerprint}");
            try
            {
                DateTime idleSince = DateTime.UtcNow;
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), stop).ConfigureAwait(false);
                    if (idleExit is not { } wait)
                        continue;
                    if (!server.Idle)
                        idleSince = DateTime.UtcNow;
                    else if (DateTime.UtcNow - idleSince >= wait)
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                // Asked to stop.
            }
        }
        finally
        {
            only.Dispose();
        }
        return 0;
    }

    /// <summary>Runs as the Windows service Windows started, until Windows stops it.</summary>
    [SupportedOSPlatform("windows")]
    public static int RunAsWindowsService(string folder)
    {
        ServiceBase.Run(new WindowsServerService(folder));
        return 0;
    }

    /// <summary>Sets the server up as a service of this computer and starts it.</summary>
    public static int Install(string? folder, string? port, string? admin, Func<string, string> password)
    {
        if (OperatingSystem.IsWindows())
            return InstallOnWindows(folder, port, admin, password);
        if (OperatingSystem.IsLinux())
            return InstallOnLinux(folder, port, admin, password);
        throw new PlatformNotSupportedException("The server installs as a service on Windows and Linux.");
    }

    /// <summary>Stops and removes the service and its program; the data folder stays.</summary>
    public static int Uninstall()
    {
        if (OperatingSystem.IsWindows())
        {
            RequireAdministrator();
            Run("sc.exe", ["stop", WindowsName], allowFailure: true);
            Run("sc.exe", ["delete", WindowsName], allowFailure: true);
            Run("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={DisplayName}"], allowFailure: true);
            DeleteProgram(WindowsProgramFolder);
        }
        else if (OperatingSystem.IsLinux())
        {
            RequireRoot();
            Run("systemctl", ["disable", "--now", LinuxName], allowFailure: true);
            File.Delete($"/etc/systemd/system/{LinuxName}.service");
            Run("systemctl", ["daemon-reload"]);
            DeleteProgram(LinuxProgramFolder);
        }
        Console.WriteLine("The service is removed; its data folder stays.");
        return 0;
    }

    private static string WindowsProgramFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Unison", "Automation Server");

    private const string LinuxProgramFolder = "/opt/unison";

    [SupportedOSPlatform("windows")]
    private static int InstallOnWindows(string? folder, string? port, string? admin, Func<string, string> password)
    {
        RequireAdministrator();
        folder = Path.GetFullPath(
            folder
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Unison", "Automation", "Server")
        );
        int listen = Port(port, folder);
        // An update: the running service lets its program go before the new one is copied.
        Run("sc.exe", ["stop", WindowsName], allowFailure: true);
        string program = Path.Combine(CopyProgram(WindowsProgramFolder), "Unison.Server.exe");
        Prepare(folder, listen, admin, password);
        string command = $"\"{program}\" server --folder \"{folder}\" --service";
        if (Run("sc.exe", ["query", WindowsName], allowFailure: true) == 0)
            Run("sc.exe", ["config", WindowsName, "binPath=", command, "start=", "auto", "obj=", WindowsAccount]);
        else
            Run(
                "sc.exe",
                ["create", WindowsName, "binPath=", command, "start=", "auto", "obj=", WindowsAccount, "DisplayName=", DisplayName]
            );
        Run(
            "sc.exe",
            ["description", WindowsName, "Keeps Unison automation suites and results, and runs them on lab computers and virtual machines."]
        );
        // Its account may change its folder; and run Hyper-V's pools where Hyper-V is there.
        Run("icacls", [folder, "/grant", $"{WindowsAccount}:(OI)(CI)M", "/T", "/Q"]);
        Run("net", ["localgroup", "Hyper-V Administrators", WindowsAccount, "/add"], allowFailure: true);
        Run("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={DisplayName}"], allowFailure: true);
        Run(
            "netsh",
            [
                "advfirewall",
                "firewall",
                "add",
                "rule",
                $"name={DisplayName}",
                "dir=in",
                "action=allow",
                "protocol=TCP",
                $"localport={listen}",
                $"program={program}",
            ]
        );
        Run("sc.exe", ["start", WindowsName]);
        Console.WriteLine($"{DisplayName} runs as the Windows service {WindowsName} on port {listen}; its data is in {folder}.");
        return 0;
    }

    private static int InstallOnLinux(string? folder, string? port, string? admin, Func<string, string> password)
    {
        RequireRoot();
        folder = Path.GetFullPath(folder ?? "/var/lib/unison");
        int listen = Port(port, folder);
        Run("systemctl", ["stop", LinuxName], allowFailure: true);
        string program = Path.Combine(CopyProgram(LinuxProgramFolder), "Unison.Server");
        if (Run("id", ["-u", LinuxName], allowFailure: true) != 0)
            Run("useradd", ["--system", "--home-dir", folder, "--shell", "/usr/sbin/nologin", LinuxName]);
        Prepare(folder, listen, admin, password);
        Run("chown", ["-R", $"{LinuxName}:{LinuxName}", folder]);
        File.WriteAllText(
            $"/etc/systemd/system/{LinuxName}.service",
            $"""
            [Unit]
            Description={DisplayName}
            After=network-online.target
            Wants=network-online.target

            [Service]
            User={LinuxName}
            WorkingDirectory={folder}
            ExecStart={program} server --folder {folder}
            Restart=on-failure

            [Install]
            WantedBy=multi-user.target

            """
        );
        Run("systemctl", ["daemon-reload"]);
        // A service that failed to start too often stays failed until told otherwise.
        Run("systemctl", ["reset-failed", LinuxName], allowFailure: true);
        Run("systemctl", ["enable", "--now", LinuxName]);
        Console.WriteLine($"{DisplayName} runs as the systemd service {LinuxName} on port {listen}; its data is in {folder}.");
        return 0;
    }

    /// <summary>The data folder with its configuration and, when it has nobody yet, its first admin.</summary>
    private static void Prepare(string folder, int port, string? admin, Func<string, string> password)
    {
        if (!File.Exists(Path.Combine(folder, "server.json")))
            AutomationServer.WriteConfig(folder, new ServerConfig(port, null));
        else if (AutomationServer.ReadConfig(folder) is { } config && config.Port != port)
            AutomationServer.WriteConfig(folder, config with { Port = port });
        if (ServerUsers.List(folder).Count > 0)
            return;
        string name = admin ?? Ask("The server's first admin: ");
        ServerUsers.Set(folder, name, password($"{name}'s password (12 characters or more): "), Roles.Admin);
    }

    /// <summary>This program and its host, copied where the service runs it from; that folder.</summary>
    private static string CopyProgram(string to)
    {
        string from = Path.GetFullPath(AppContext.BaseDirectory);
        if (!string.Equals(from.TrimEnd(Path.DirectorySeparatorChar), to, StringComparison.OrdinalIgnoreCase))
        {
            foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
        return to;
    }

    /// <summary>
    /// Deletes the service's program folder. Windows keeps a running program's files, so when this one runs from there,
    /// a command deletes it a moment after this process ends.
    /// </summary>
    private static void DeleteProgram(string folder)
    {
        if (!Directory.Exists(folder))
            return;
        bool fromThere = Path.GetFullPath(AppContext.BaseDirectory).StartsWith(folder, StringComparison.OrdinalIgnoreCase);
        if (!fromThere || !OperatingSystem.IsWindows())
        {
            Directory.Delete(folder, recursive: true);
            return;
        }
        ProcessStartInfo later = new("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "/c", "ping", "-n", "3", "127.0.0.1", ">nul", "&", "rmdir", "/s", "/q", folder })
            later.ArgumentList.Add(argument);
        Process.Start(later)?.Dispose();
    }

    /// <summary>The port given; else the one an earlier install configured in the folder; else the default.</summary>
    private static int Port(string? given, string folder) =>
        given is null
            ? File.Exists(Path.Combine(folder, "server.json"))
                ? AutomationServer.ReadConfig(folder).Port
                : ServerClient.DefaultPort
            : int.TryParse(given, out int port) && port is > 0 and < 65536
                ? port
                : throw new ArgumentException($"--port takes a port number, not \"{given}\".");

    private static string Ask(string prompt)
    {
        if (Console.IsInputRedirected)
            throw new InvalidOperationException("Give the first admin with --admin.");
        Console.Error.Write(prompt);
        return Console.ReadLine()?.Trim() is { Length: > 0 } answer ? answer : throw new ArgumentException("No name given.");
    }

    private static void RequireAdministrator()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException(
                "Installing a service takes an administrator: run this in a terminal opened as administrator."
            );
    }

    private static void RequireRoot()
    {
        if (Environment.UserName != "root")
            throw new UnauthorizedAccessException("Installing a service takes root: run this with sudo.");
    }

    /// <summary>Runs a system command, its output shown; its exit code.</summary>
    private static int Run(string program, IReadOnlyList<string> arguments, bool allowFailure = false)
    {
        ProcessStartInfo start = new(program)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !allowFailure)
            throw new InvalidOperationException($"{program} {string.Join(' ', arguments)} failed ({process.ExitCode}): {output.Trim()}");
        return process.ExitCode;
    }

    /// <summary>The server as Windows runs a service: started and stopped by the Service Control Manager.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class WindowsServerService : ServiceBase
    {
        private readonly string _folder;
        private readonly CancellationTokenSource _stop = new();
        private Task? _running;

        public WindowsServerService(string folder)
        {
            _folder = folder;
            ServiceName = WindowsName;
            // Its own log is server.log in its folder; Windows' event log would need a source its account cannot make.
            AutoLog = false;
        }

        protected override void OnStart(string[] args) => _running = Task.Run(() => RunAsync(_folder, null, _ => { }, _stop.Token));

        protected override void OnStop()
        {
            _stop.Cancel();
            _running?.Wait(TimeSpan.FromSeconds(30));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _stop.Dispose();
            base.Dispose(disposing);
        }
    }
}
