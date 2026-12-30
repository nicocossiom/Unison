using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Server.VirtualMachines;

namespace Unison.Server;

/// <summary>
/// The server program: runs a server on a folder, as a service too, and does what only the computer of a server or of
/// its lab does: adding people, readying lab computers over SSH, and building virtual machine templates. People reach
/// these through <c>unison</c>, which hands them to this program.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Program
{
    private static bool Spanish => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";

    private static string Usage => $$"""
        unison server --folder folder [--exit-when-idle minutes]
        unison server install [--folder folder] [--port 47950] [--admin name] | server uninstall
          {{(Spanish ? "Instala el servidor como servicio de inicio automático. Usa permisos de administrador en Windows o sudo en Linux." : "As a service of this computer (Windows: as administrator; Linux: with sudo), started with it.")}}
        unison user --folder folder --name name [--role admin|tester|viewer] [--keep-password]
        unison check|prepare|clean computer... [--host folder] [--app name=folder\program.exe] [--session file]
        unison vm template --iso file --openssh file.msi|file.zip --out folder [--edition name] [--qemu folder] [--install folder] [--host folder] [--core] [--virtio virtio-win.iso] [--setup newer-windows.iso]
        unison vm vhdx --template folder [--qemu folder]
        unison vm proxmox-import --template folder --proxmox https://host:8006 --node name --token user@realm!name [--fingerprint sha256] [--storage local-lvm] [--upload-storage local] [--bridge vmbr0] [--virtio virtio-win.iso] [--qemu folder]
        unison vm proxmox-secret --folder server-folder --pool name   {{(Spanish ? "(lee el secreto de la entrada estándar)" : "(reads the secret from standard input)")}}
        unison vm try --template folder [--provider qemu|hyperv|libvirt|proxmox] [--host folder] [--program folder] [--memory MB] [--cpus n]
                              [--switch name] [--connection uri-or-address] [--node name] [--token user@realm!name] [--fingerprint sha256]
                              [--screenshot file.png] [--check script.ps1]
          {{(Spanish ? "Para usar Proxmox, guarda el secreto del token en la variable UNISON_PROXMOX_SECRET." : "Proxmox reads the token's secret from UNISON_PROXMOX_SECRET here.")}}
        """;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            return args.FirstOrDefault() switch
            {
                "check" or "prepare" or "clean" when args.Length >= 2 => await ComputersAsync(args),
                "server" => await ServeAsync(args),
                "user" => AddUser(args),
                "vm" when args.Length >= 2 && args[1] == "template" => await VmTemplateAsync(args),
                "vm" when args.Length >= 2 && args[1] == "try" => await VmTryAsync(args),
                "vm" when args.Length >= 2 && args[1] == "vhdx" => await VmVhdxAsync(args),
                "vm" when args.Length >= 2 && args[1] == "proxmox-import" => await VmProxmoxImportAsync(args),
                "vm" when args.Length >= 2 && args[1] == "proxmox-secret" => VmProxmoxSecret(args),
                "--version" or "version" => PrintVersion(),
                _ => Help(),
            };
        }
        catch (Exception exception)
            when (exception
                    is IOException
                        or TimeoutException
                        or JsonException
                        or InvalidOperationException
                        or ArgumentException
                        or UnauthorizedAccessException
                        or ObjectDisposedException
                        or System.Net.Sockets.SocketException
                        or System.ComponentModel.Win32Exception
            )
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static int PrintVersion()
    {
        System.Reflection.Assembly assembly = typeof(Program).Assembly;
        string version = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is [System.Reflection.AssemblyInformationalVersionAttribute informational, ..]
            ? informational.InformationalVersion
            : assembly.GetName().Version?.ToString() ?? "?";
        Console.WriteLine($"Unison.Server {version}");
        return 0;
    }

    private static int Help()
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }

    private static string? Option(string[] args, string name)
    {
        int end = Array.IndexOf(args, "--");
        int at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length && (end < 0 || at < end) ? args[at + 1] : null;
    }

    private static string Required(string[] args, string name) =>
        Option(args, name) ?? throw new ArgumentException(Spanish ? $"Falta {name}.\n{Usage}" : $"{name} is needed.\n{Usage}");

    private static string Password(string prompt)
    {
        if (Environment.GetEnvironmentVariable("UNISON_PASSWORD") is { Length: > 0 } given)
            return given;
        if (Console.IsInputRedirected)
            throw new InvalidOperationException(Spanish ? "Indica la contraseña en la variable UNISON_PASSWORD." : "No password: set UNISON_PASSWORD.");
        Console.Error.Write(prompt);
        List<char> typed = [];
        while (Console.ReadKey(true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace && typed.Count > 0)
                typed.RemoveAt(typed.Count - 1);
            else if (!char.IsControl(key.KeyChar))
                typed.Add(key.KeyChar);
        }
        Console.Error.WriteLine();
        return new string([.. typed]);
    }

    /// <summary>Every value of an option given more than once.</summary>
    private static List<string> Options(string[] args, string name)
    {
        int end = Array.IndexOf(args, "--");
        List<string> values = [];
        for (int i = 0; i + 1 < args.Length && (end < 0 || i < end); i++)
        {
            if (args[i] == name)
                values.Add(args[++i]);
        }
        return values;
    }

    private static async Task<int> ServeAsync(string[] args)
    {
        if (args.Length >= 2 && args[1] == "install")
            return ServerService.Install(Option(args, "--folder"), Option(args, "--port"), Option(args, "--admin"), Password);
        if (args.Length >= 2 && args[1] == "uninstall")
            return ServerService.Uninstall();
        string folder = Required(args, "--folder");
        if (Array.IndexOf(args, "--service") >= 0 && OperatingSystem.IsWindows())
            return ServerService.RunAsWindowsService(folder);
        TimeSpan? idleExit = Option(args, "--exit-when-idle") is { } minutes
            ? TimeSpan.FromMinutes(double.Parse(minutes, CultureInfo.InvariantCulture))
            : null;
        // A person's own server, started by the Studio or the command line, configures itself the first time.
        if (idleExit is not null && !File.Exists(Path.Combine(folder, "server.json")))
            AutomationServer.WriteConfig(folder, LocalConfig());
        using CancellationTokenSource stop = new();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        // systemd, and anything else that ends a process politely, sends SIGTERM.
        using PosixSignalRegistration terminate = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM,
            context =>
            {
                context.Cancel = true;
                stop.Cancel();
            }
        );
        return await ServerService.RunAsync(folder, idleExit, Console.WriteLine, stop.Token);
    }

    /// <summary>
    /// A person's own server's first configuration: no connected computers yet, and one pool from the best virtual machine
    /// template found: the stripped-down "core" image when there is one, as it starts fastest and uses least memory.
    /// </summary>
    private static ServerConfig LocalConfig()
    {
        string vmFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unison-VM");
        string templates = Path.Combine(vmFolder, "templates");
        string qemu = Path.Combine(vmFolder, "qemu");
        string[] found = Directory.Exists(templates)
            ? [.. Directory.GetDirectories(templates).Where(template => File.Exists(Path.Combine(template, VmTemplate.FileName)))]
            : [];
        string? best =
            found.FirstOrDefault(template => Path.GetFileName(template).Contains("core", StringComparison.OrdinalIgnoreCase))
            ?? found.FirstOrDefault();
        List<VmPoolConfig> pools = best is null
            ? []
            : [new VmPoolConfig(Path.GetFileName(best), best, Max: 2, Program: Directory.Exists(qemu) ? qemu : null)];
        // The host beside this program.
        return new ServerConfig(0, null, pools, Local: true);
    }

    private static int AddUser(string[] args)
    {
        // A server's first person is made here, on its computer, as its admin; later ones too, or from the Studio.
        ServerUsers.Set(
            Required(args, "--folder"),
            Required(args, "--name"),
            Array.IndexOf(args, "--keep-password") >= 0 ? null : Password(Spanish ? "Nueva contraseña: " : "New password: "),
            Option(args, "--role") ?? Roles.Tester
        );
        Console.WriteLine(Spanish ? "Guardado." : "Saved.");
        return 0;
    }

    private static async Task<int> VmTemplateAsync(string[] args)
    {
        await VirtualMachines.QemuTemplate.BuildAsync(
            Required(args, "--iso"),
            Required(args, "--openssh"),
            Required(args, "--out"),
            Option(args, "--edition") ?? "Windows 11 Pro",
            Option(args, "--qemu"),
            Option(args, "--install"),
            Option(args, "--host"),
            Array.IndexOf(args, "--core") >= 0,
            Option(args, "--virtio"),
            Option(args, "--setup"),
            step => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {step}")
        );
        Console.WriteLine(Spanish ? "Plantilla lista." : "Template ready.");
        return 0;
    }

    /// <summary>Converts a template's disk to VHDX beside it and names it in its vm.json, so Hyper-V pools can use it.</summary>
    private static async Task<int> VmVhdxAsync(string[] args)
    {
        string vhdx = await VirtualMachines.HyperV.ConvertTemplateAsync(Required(args, "--template"), Option(args, "--qemu"));
        Console.WriteLine(Spanish ? $"Disco de Hyper-V listo: {vhdx}" : $"Hyper-V disk ready: {vhdx}");
        return 0;
    }

    /// <summary>
    /// Prepares a template's disk for Proxmox once (the guest agent and its driver, from a virtio-win disc), then imports
    /// it to Proxmox as a template its pools clone.
    /// </summary>
    private static async Task<int> VmProxmoxImportAsync(string[] args)
    {
        string template = Required(args, "--template");
        void Progress(string step) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {step}");
        if (VirtualMachines.VmTemplate.Load(template).ProxmoxDisk is null)
            await VirtualMachines.Proxmox.PrepareAsync(template, Required(args, "--virtio"), Option(args, "--qemu"), Progress);
        int vmid = await VirtualMachines.Proxmox.ImportAsync(
            template,
            Required(args, "--proxmox"),
            Required(args, "--node"),
            Required(args, "--token"),
            ProxmoxSecretHere(),
            Option(args, "--fingerprint"),
            Option(args, "--storage") ?? "local-lvm",
            Option(args, "--upload-storage") ?? "local",
            Option(args, "--bridge") ?? "vmbr0",
            Progress
        );
        Console.WriteLine(Spanish ? $"Plantilla de Proxmox lista: {vmid}" : $"Proxmox template ready: {vmid}");
        return 0;
    }

    /// <summary>Stores a pool's Proxmox token secret, read from standard input, in a server's folder.</summary>
    private static int VmProxmoxSecret(string[] args)
    {
        string secret = Console.In.ReadLine()?.Trim() ?? "";
        if (secret.Length == 0)
            throw new ArgumentException(Spanish ? "Introduce el secreto del token por la entrada estándar." : "Give the token's secret on standard input.");
        VirtualMachines.Proxmox.StoreSecret(Required(args, "--folder"), Required(args, "--pool"), secret);
        Console.WriteLine(Spanish ? "Se ha guardado el secreto del token." : "Stored.");
        return 0;
    }

    private static string ProxmoxSecretHere() =>
        Environment.GetEnvironmentVariable(VirtualMachines.Proxmox.SecretVariable) is { Length: > 0 } secret
            ? secret
            : throw new ArgumentException(Spanish ? $"Guarda el secreto del token en la variable {VirtualMachines.Proxmox.SecretVariable}." : $"Set {VirtualMachines.Proxmox.SecretVariable} to the token's secret.");

    /// <summary>
    /// Starts a machine from a template, waits for its desktop, starts the host on it, then gives it back; how long each
    /// took. Hyper-V, libvirt and Proxmox keep the machine with its saved desktop, so the next try resumes it.
    /// </summary>
    private static async Task<int> VmTryAsync(string[] args)
    {
        string template = Required(args, "--template");
        string host = Option(args, "--host") ?? Path.Combine(AppContext.BaseDirectory, "host");
        string work = Path.Combine(Path.GetTempPath(), "unison-vm-try");
        Directory.CreateDirectory(work);
        VirtualMachines.VmPoolConfig pool = new(
            "try",
            template,
            Provider: Option(args, "--provider") ?? "qemu",
            MemoryMb: int.Parse(Option(args, "--memory") ?? "4096", CultureInfo.InvariantCulture),
            Cpus: int.Parse(Option(args, "--cpus") ?? "2", CultureInfo.InvariantCulture),
            Program: Option(args, "--program"),
            Switch: Option(args, "--switch"),
            Connection: Option(args, "--connection"),
            Node: Option(args, "--node"),
            Token: Option(args, "--token"),
            Fingerprint: Option(args, "--fingerprint")
        );
        VirtualMachines.IVmProvider provider = VirtualMachines.VmProviders.Create(pool, work);
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        VirtualMachines.IVmLease lease = await provider.StartAsync("try-1", HostProtocol.DefaultPort);
        Console.WriteLine($"{(lease.Resumed ? "resumed" : "started")} in {clock.Elapsed.TotalSeconds:0.0} s at {lease.Ssh.Address}");
        try
        {
            clock.Restart();
            string progressPicture = Path.Combine(Path.GetTempPath(), lease.Name + "-progress.png");
            ComputerSetup setup = await VirtualMachines.VmProviders.WaitReadyAsync(
                lease,
                TimeSpan.FromMinutes(10),
                Path.GetTempPath(),
                default,
                async state =>
                {
                    Console.WriteLine($"{state} (screen: {progressPicture})");
                    try
                    {
                        await lease.ScreenshotAsync(progressPicture);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidOperationException)
                    {
                        // It is restarting.
                    }
                }
            );
            ComputerCheck check = await setup.CheckAsync();
            Console.WriteLine(
                Spanish ? $"Escritorio disponible en {clock.Elapsed.TotalSeconds:0.0} s. Sistema: {check.Os}. Usuario: {check.User}. Espacio libre: {check.FreeGb} GB." : $"desktop ready in {clock.Elapsed.TotalSeconds:0.0} s: {check.Os}, {check.User} signed in, {check.FreeGb} GB free"
            );
            if (Option(args, "--check") is { } checkScript)
                Console.WriteLine((await setup.RunAsync(await File.ReadAllTextAsync(checkScript))).TrimEnd());
            clock.Restart();
            System.Diagnostics.Stopwatch step = System.Diagnostics.Stopwatch.StartNew();
            PreparedComputer ready = await setup.PrepareAsync(
                host,
                [],
                progress: next =>
                {
                    Console.WriteLine(Spanish ? $"  {step.Elapsed.TotalSeconds:0.0} s. Siguiente paso: {next}" : $"  {step.Elapsed.TotalSeconds:0.0} s, then: {next}");
                    step.Restart();
                }
            );
            Console.WriteLine(
                Spanish ? $"Host en {ready.Address} ({clock.Elapsed.TotalSeconds:0.0} s): {(ready.Problem is null ? "disponible" : "no disponible. " + ready.Problem)}" : $"host {(ready.Problem is null ? "ready" : "NOT ready: " + ready.Problem)} in {clock.Elapsed.TotalSeconds:0.0} s at {ready.Address}"
            );
            if (ready.Problem is null)
            {
                await using AutomationSession session = new(
                    new SessionOptions
                    {
                        Recordings = ScreenRecordings.Never,
                        ScreenshotSteps = false,
                        ShowFrame = false,
                        PauseWhenControlled = false,
                    }
                );
                Computer computer = await session.ConnectAsync(ready.Address, ready.Key, default, ready.Fingerprint);
                Console.WriteLine(Spanish ? $"Conexión establecida con el Host de {computer.Name} ({computer.Info?.Os})" : $"connected to its host: {computer.Name}, {computer.Info?.Os}");
            }
            if (Option(args, "--screenshot") is { } picture)
                await lease.ScreenshotAsync(picture);
            if (ready.Problem is not null)
                return 1;
        }
        finally
        {
            clock.Restart();
            await lease.DisposeAsync();
            Console.WriteLine(Spanish ? $"Máquina virtual detenida y eliminada en {clock.Elapsed.TotalSeconds:0.0} s" : $"stopped and thrown away in {clock.Elapsed.TotalSeconds:0.0} s");
        }
        return 0;
    }

    private static async Task<int> ComputersAsync(string[] args)
    {
        List<string> computers = [];
        List<AppDeployment> apps = [];
        string host = Path.Combine(AppContext.BaseDirectory, "host");
        string session = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Unison",
            "Automation",
            "session.json"
        );
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--host" when i + 1 < args.Length:
                    host = args[++i];
                    break;
                case "--session" when i + 1 < args.Length:
                    session = args[++i];
                    break;
                case "--app" when i + 1 < args.Length && args[i + 1].IndexOf('=') > 0:
                    string app = args[++i];
                    string path = Path.GetFullPath(app[(app.IndexOf('=') + 1)..]);
                    apps.Add(new AppDeployment(app[..app.IndexOf('=')], Path.GetDirectoryName(path)!, Path.GetFileName(path), []));
                    break;
                default:
                    computers.Add(args[i]);
                    break;
            }
        }

        int failures = 0;
        List<PreparedComputer> prepared = [];
        foreach (string computer in computers)
        {
            ComputerSetup setup = new(computer);
            try
            {
                switch (args[0])
                {
                    case "check":
                        ComputerCheck check = await setup.CheckAsync();
                        Console.WriteLine(
                            Spanish ? $"{computer}: {check.Computer}, {check.Os}, {check.User} {(check.SignedIn ? "con sesión iniciada" : "sin sesión iniciada")}{(check.Locked ? ", escritorio bloqueado" : "")}, {check.FreeGb} GB libres" : $"{computer}: {check.Computer}, {check.Os}, {check.User} {(check.SignedIn ? "signed in" : "NOT signed in")}{(check.Locked ? ", locked" : "")}, {check.FreeGb} GB free"
                        );
                        break;
                    case "clean":
                        await setup.CleanAsync();
                        Console.WriteLine($"{computer}: clean");
                        break;
                    default:
                        PreparedComputer ready = await setup.PrepareAsync(
                            host,
                            apps,
                            progress: step => Console.WriteLine($"{computer}: {step}")
                        );
                        prepared.Add(ready);
                        Console.WriteLine($"{computer}: {(ready.Problem is null ? "ready" : ready.Problem)}");
                        if (ready.Key.Length == 0)
                            failures++;
                        break;
                }
            }
            catch (Exception exception)
                when (exception is IOException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Console.Error.WriteLine($"{computer}: {exception.Message}");
                failures++;
            }
        }
        if (args[0] == "prepare")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(session))!);
            await File.WriteAllTextAsync(
                session,
                JsonSerializer.Serialize(prepared.Where(each => each.Key.Length > 0).ToList(), SessionJson.Default.ListPreparedComputer)
            );
        }
        return failures == 0 ? 0 : 1;
    }
}
