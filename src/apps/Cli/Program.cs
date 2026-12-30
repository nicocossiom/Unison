using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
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

namespace Unison.Cli;

/// <summary>
/// Automation from the command line, for people and pipelines: a client of a server, the computer's own or a shared one.
/// What only a server's or a lab's computer does (running a server, its people, readying lab computers, virtual machine
/// templates) it hands to the server program. Computers are SSH names; a server's password comes from
/// <c>UNISON_PASSWORD</c> or is asked for.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Program
{
    private static bool Spanish => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";

    private static string Usage => $$"""
        unison winforms displays
        unison winforms reference File.cs --output reference.png [--baseline before.png --diff delta.png]
        unison winforms list INPUT
        unison winforms describe INPUT Namespace.Type
        unison winforms render INPUT --all --output-dir folder
        unison winforms render INPUT [--no-build|--no-restore] [--jobs 1..8] [--form Namespace.Type] --output file.png [--dpi n] [--native-dpi] [--width px] [--height px]
          [--culture name] [--theme system|classic|light|dark] [--unison-theme file] [--font font] [--scale fixed]
          [--mode runtime|layout|designer|surface] [--arg name=value]... [--set [child.]Property=value]...
          {{(Spanish ? "[--isolate|--reuse] Al generar entre 2 y 8 variantes compatibles de una superficie o un diseño, se usa un único proceso. Usa --isolate para generar cada variante en un proceso independiente." : "[--isolate|--reuse] Compatible batches of 2–8 surface or designer variants share a worker by default. Use --isolate for fresh processes.")}}
          {{(Spanish ? "MCP, --watch y --stdin reutilizan las vistas previas compatibles durante un máximo de 8 fotogramas o hasta que transcurran 10 segundos sin actividad." : "MCP, --watch and --stdin also reuse compatible single previews for up to 8 frames or 10 idle seconds.")}}
          [--display DISPLAY1] [--inspect] [--expect name.rule=value]... [--annotate bounds,names,issues]
          [--baseline before.png --diff delta.png [--max-changed-pixels n]]
          [--matrix file.json] [--state file.json] [--open comboName] [--watch]
          {{(Spanish ? "INPUT admite un ensamblado, un proyecto .csproj ya compilado o un archivo .cs (en este caso se compila el proyecto) [--configuration name] [--framework tfm]." : "INPUT is an assembly, built project.csproj or source.cs (builds the project) [--configuration name] [--framework tfm].")}}
          {{(Spanish ? "Si usas un archivo .cs, puedes omitir el tipo. winforms render --stdin lee una lista de argumentos en formato JSON por línea." : "With .cs input the type may be omitted. winforms render --stdin reads JSON argument arrays, one per line.")}}
          {{(Spanish ? "Cada opción --form o --control inicia un grupo. En Windows, usa solo controles WinForms de confianza. El resultado se muestra en formato JSON." : "Each --form or --control starts a new group. Executes trusted WinForms controls on Windows. Prints JSON.")}}
        unison check|prepare|clean computer... [--host folder] [--app name=folder\program.exe] [--session file]
        unison bundle folder --program file [--name text] [--timeout minutes] [--app name=folder\program.exe]... --output file.zip [-- arguments...]
        unison server --folder folder [--exit-when-idle minutes]
        unison server install [--folder folder] [--port 47950] [--admin name] | server uninstall
          {{(Spanish ? "Instala el servidor como servicio de inicio automático. Usa permisos de administrador en Windows o sudo en Linux." : "As a service of this computer (Windows: as administrator; Linux: with sudo), started with it.")}}
        unison user --folder folder --name name [--role admin|tester|viewer] [--keep-password]
        unison computers [--server address [--user name] [--fingerprint hex]]
        unison machine get pool [--keep] [--hours n] [--memory GB] [--cpus n] [--disk GB] | release name | screenshot name file.png  [--server address [--user name] [--fingerprint hex]]
        unison test project.csproj --list [--runtime rid]
        unison test project.csproj [--server address [--user name] [--fingerprint hex]] SETUP [FILTER] [--runtime rid] [--timeout minutes] [--junit file] [--plan] [-- arguments...]
        unison submit file.zip [--server address [--user name] [--fingerprint hex]] SETUP [FILTER] [--wait] [--junit file]
        unison run suite [--version v] [--server address [--user name] [--fingerprint hex]] SETUP [FILTER] [--plan] [--wait] [--junit file]
        unison suites | tests suite [--version v] | delete-suite suite [--version v]  [--server address [--user name] [--fingerprint hex]]
        unison setups | setup save name SETUP | setup delete name  [--server address [--user name] [--fingerprint hex]]
        unison results run [--server address [--user name] [--fingerprint hex]]
        unison runs [--server address [--user name] [--fingerprint hex]]

          {{(Spanish ? "SETUP:  usa --setup nombre o indica los equipos que quieres usar solo en esta ejecución:" : "SETUP:  --setup name, or computers for this run alone:")}} [--this] [--vm pool[:count]]... [--computer name]...
                  [--actor actor=computer]... {{(Spanish ? "donde el equipo puede ser \"this\", un equipo del laboratorio o pool:n" : "where a computer is \"this\", a lab computer, or pool:n")}}
          {{(Spanish ? "Si omites --server, el servidor local se inicia cuando hace falta y se cierra al quedar inactivo." : "Without --server: this computer's own server, started when needed and gone once idle; --server folder: the")}}
          {{(Spanish ? "Usa --server carpeta para iniciar el servidor local de esa carpeta." : "local server of that folder.")}}
          FILTER: [--test id-name-or-pattern]... [--tag tag]... [--exclude-tag tag]... [--scenario name]... [--param name=value]...
                  [--video compact|balanced|smooth|detailed|fps,width,quality]
                  [--recordings OnFailure|Always|Never] [--speed full|watchable|slow] [--apps background|front|headless]
                  [--retries n] [--test-timeout seconds] [--fail-fast] [--rerun-failed run]
          {{(Spanish ? "En los patrones, * representa cualquier texto y ? un solo carácter. Para ejecutar una prueba marcada como explícita, indica su ID o su nombre." : "A pattern has * for any text and ? for one character. Tests marked explicit run only when named by id or name.")}}
          {{(Spanish ? "Con --rerun-failed se ignora la selección actual y se repiten las pruebas que fallaron o quedaron sin ejecutar en una ejecución anterior." : "--rerun-failed runs again the failed and not run tests of an earlier run, instead of the tests chosen.")}}
        unison recording run [recording-entry.json [--out file.mp4]] [--server address --user name]
        unison video-estimate [--video compact|balanced|smooth|detailed|fps,width,quality] [--source-width n --source-height n] [--streams n]
        unison cancel run [--server address [--user name] [--fingerprint hex]]
        unison video-quality run compact|balanced|smooth|detailed|fps,width,quality [--server address [--user name] [--fingerprint hex]]
        unison speed run full|watchable|slow [--server address [--user name] [--fingerprint hex]]
        unison vm template --iso file --openssh file.msi|file.zip --out folder [--edition name] [--qemu folder] [--install folder] [--host folder] [--core] [--virtio virtio-win.iso] [--setup newer-windows.iso]
        unison vm vhdx --template folder [--qemu folder]
        unison vm proxmox-import --template folder --proxmox https://host:8006 --node name --token user@realm!name [--fingerprint sha256] [--storage local-lvm] [--upload-storage local] [--bridge vmbr0] [--virtio virtio-win.iso] [--qemu folder]
        unison vm proxmox-secret --folder server-folder --pool name   {{(Spanish ? "(lee el secreto de la entrada estándar)" : "(reads the secret from standard input)")}}
        unison vm try --template folder [--provider qemu|hyperv|libvirt|proxmox] [--host folder] [--program folder] [--memory MB] [--cpus n]
                              [--switch name] [--connection uri-or-address] [--node name] [--token user@realm!name] [--fingerprint sha256]
                              [--screenshot file.png] [--check script.ps1]
          {{(Spanish ? "Para usar Proxmox, guarda el secreto del token en la variable UNISON_PROXMOX_SECRET." : "Proxmox reads the token's secret from UNISON_PROXMOX_SECRET here.")}}
        unison doctor [--server address [--user name] [--fingerprint hex]]
        unison --version
          {{(Spanish ? "Comprueba si el equipo está listo para ejecutar pruebas, propone soluciones y comprueba la conexión al servidor indicado en --server o en UNISON_SERVER." : "Checks what testing here needs, and says what to do about each problem; with a server (or UNISON_SERVER), that it can be used.")}}
        unison app --port N call [name=value...] [+ call...] | app --port N --stdin | app list
          {{(Spanish ? "Se conecta al endpoint de una aplicación en ejecución. Indica un puerto libre mediante --automation-port N o UNISON. Las respuestas se muestran en formato JSON." : "Calls a running app's endpoint by hand (started with --automation-port N, or UNISON on any free port), each answer printed as JSON.")}}
        """;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            return args.FirstOrDefault() switch
            {
                "winforms" or "render-form" => await RenderForm.RunAsync(args),
                "server" or "user" or "check" or "prepare" or "clean" or "vm" => await ServerProgramAsync(args),
                "recording" when args.Length >= 2 => await RecordingAsync(args),
                "video-estimate" => VideoEstimate(args),
                "bundle" => Bundle(args),
                "submit" => await SubmitAsync(args),
                "test" when args.Length >= 2 => await TestAsync(args),
                "run" when args.Length >= 2 => await RunSuiteAsync(args),
                "suites" => await SuitesAsync(args),
                "tests" when args.Length >= 2 => await TestsAsync(args),
                "delete-suite" when args.Length >= 2 => await DeleteSuiteAsync(args),
                "setups" => await SetupsAsync(args),
                "setup" when args.Length >= 3 && args[1] is "save" or "delete" => await SetupAsync(args),
                "results" when args.Length >= 2 => await ResultsAsync(args),
                "runs" => await RunsAsync(args),
                "cancel" => await CancelAsync(args),
                "video-quality" when args.Length >= 3 => await VideoQualityAsync(args),
                "speed" when args.Length >= 3 => await SpeedAsync(args),
                "computers" => await ServerComputersAsync(args),
                "machine" when args.Length >= 3 && args[1] is "get" or "release" || args.Length >= 4 && args[1] == "screenshot" =>
                    await MachineAsync(args),
                "app" when args.Length >= 2 => await AppCalls.RunAsync(args),
                "mcp" => await McpServer.RunAsync(args),
                "doctor" => await Doctor.RunAsync(args, SignInAsync),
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
                        or StreamJsonRpc.RemoteRpcException
                        or ObjectDisposedException
                        or System.Net.Sockets.SocketException
                        or System.Net.WebSockets.WebSocketException
                        or System.ComponentModel.Win32Exception
            )
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static async Task<int> RecordingAsync(string[] args)
    {
        using var client = await SignInAsync(args);
        if (args.Length == 2 || args[2].StartsWith("--", StringComparison.Ordinal))
        {
            foreach (var file in await client.Server.RunFilesAsync(args[1]))
                if (("/" + file.Path.Replace('\\', '/')).Contains("/recordings/", StringComparison.OrdinalIgnoreCase) && file.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    Console.WriteLine(file.Path);
            return 0;
        }
        string? output = Option(args, "--out");
        if (output == null && await client.Server.LocalRecordingAsync(args[1], args[2]) is { } existing)
        {
            Console.WriteLine(existing);
            return 0;
        }
        output ??= await client.RecordingNameAsync(args[1], args[2]);
        string path = Path.GetFullPath(output);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                await client.DownloadRecordingAsync(args[1], args[2], file);
            File.Move(temp, path);
        }
        finally
        {
            File.Delete(temp);
        }
        Console.WriteLine(path);
        return 0;
    }

    private static int VideoEstimate(string[] args)
    {
        VideoSettings settings = VideoSettings.Parse(Option(args, "--video"));
        double Number(string key, double fallback)
        {
            if (Option(args, key) is not { } value)
                return fallback;
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) && double.IsFinite(result))
                return result;
            throw new ArgumentException(Spanish ? $"Indica un número para {key}." : $"Give a number for {key}.");
        }
        double sourceWidth = Number("--source-width", 1600), sourceHeight = Number("--source-height", 900);
        if (sourceWidth is < 1 or > 65536 || sourceHeight is < 1 or > 65536 || sourceWidth != Math.Truncate(sourceWidth) || sourceHeight != Math.Truncate(sourceHeight))
            throw new ArgumentException(Spanish ? "Las dimensiones deben ser números enteros de 1 a 65536 píxeles." : "Source dimensions must be positive whole pixels up to 65536.");
        var source = new VideoSize((int)sourceWidth, (int)sourceHeight);
        var mp4 = settings.EstimateMp4(source);
        double streams = Number("--streams", 1);
        if (streams < 1 || streams > int.MaxValue || streams != Math.Truncate(streams))
            throw new ArgumentException(Spanish ? "El número de transmisiones debe ser un entero mayor que cero." : "Use a positive whole number of streams.");
        double writes = settings.SurfaceMegabytesPerSecond(source) * streams;
        if (Spanish)
        {
            Console.WriteLine($"Transmisiones: {streams}. Resolución ajustada: {mp4.Size.Width} × {mp4.Size.Height} píxeles. Hasta {settings.Fps} fps.");
            Console.WriteLine($"Tasa de bits prevista para H.264 con cambios continuos: {mp4.Mbps * streams:F2} Mbps (unos {mp4.MegabytesPerMinute * streams:F2} MB/min sin contar el contenedor MP4).");
            Console.WriteLine($"Antes de detectar los cambios, se escriben hasta {writes:F2} MB/s en la memoria compartida del equipo.");
        }
        else
        {
            Console.WriteLine(FormattableString.Invariant($"{streams} stream(s), up to {settings.Fps} fps, fitted source {mp4.Size.Width}x{mp4.Size.Height}"));
            Console.WriteLine(FormattableString.Invariant($"H.264 MP4 target with continuous changes: {mp4.Mbps * streams:F2} Mbps (~{mp4.MegabytesPerMinute * streams:F2} MB/min before container overhead)"));
            Console.WriteLine(FormattableString.Invariant($"Local shared memory writes up to {writes:F2} MB/s before change detection."));
        }
        Console.WriteLine(Spanish ? "El consumo de ancho de banda de WebRTC depende del número de espectadores y de la red. Si nadie está viendo la grabación, no se transmite vídeo en directo." : "Live WebRTC bandwidth depends on viewers and network feedback. Recording alone uses no live video uplink.");
        return 0;
    }

    private static int PrintVersion()
    {
        System.Reflection.Assembly assembly = typeof(Program).Assembly;
        string version = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is [System.Reflection.AssemblyInformationalVersionAttribute informational, ..]
            ? informational.InformationalVersion
            : assembly.GetName().Version?.ToString() ?? "?";
        Console.WriteLine($"unison {version}");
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

    /// <summary>
    /// Connects to the server given: an address, signing in as <c>--user</c>; or, without <c>--server</c> or with the
    /// folder of one, this computer's own server, started now when it is not running, which needs no sign-in.
    /// </summary>
    internal static async Task<ServerClient> SignInAsync(string[] args)
    {
        string? server = Option(args, "--server");
        if (server is null || Directory.Exists(server))
        {
            (string address, string fingerprint) = await LocalServer.EnsureAsync(server);
            return await ServerClient.ConnectAsync(address, null, null, fingerprint);
        }
        return await ServerClient.ConnectAsync(server, Required(args, "--user"), Password(Spanish ? "Contraseña: " : "Password: "), Option(args, "--fingerprint"));
    }

    /// <summary>Runs a command of the server program in this console: its output, input and exit code are this one's.</summary>
    private static async Task<int> ServerProgramAsync(string[] args)
    {
        if (!File.Exists(LocalServer.Program))
            throw new FileNotFoundException(
                Spanish ? $"unison {args[0]} necesita el programa del servidor. Falta {LocalServer.Program}." : $"unison {args[0]} needs the server program, which is not installed: {LocalServer.Program} is missing."
            );
        System.Diagnostics.ProcessStartInfo start = new(LocalServer.Program) { UseShellExecute = false };
        foreach (string argument in args)
            start.ArgumentList.Add(argument);
        using System.Diagnostics.Process process =
            System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException(Spanish ? $"No se pudo iniciar {LocalServer.Program}." : $"{LocalServer.Program} did not start.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private static int Bundle(string[] args)
    {
        string folder = Path.GetFullPath(args.Length > 1 ? args[1] : throw new ArgumentException(Usage));
        string output = Path.GetFullPath(Required(args, "--output"));
        int end = Array.IndexOf(args, "--");
        string program = Required(args, "--program");
        TestManifest? built = ManifestOf(Path.Combine(folder, program));
        string kind = built?.Kind ?? SuiteKinds.Program;
        // The apps under test it carries: name=path of the executable, its folder copied whole.
        Dictionary<string, string> appFolders = new(StringComparer.OrdinalIgnoreCase);
        List<BundleApp> apps = [];
        foreach (string app in Options(args, "--app"))
        {
            int equals = app.IndexOf('=');
            if (equals <= 0)
                throw new ArgumentException(Spanish ? $"El formato de --app es nombre=carpeta\\programa.exe. Valor recibido: {app}." : $"--app takes name=folder\\program.exe, not {app}.");
            string path = Path.GetFullPath(app[(equals + 1)..]);
            appFolders[app[..equals]] = Path.GetDirectoryName(path)!;
            apps.Add(new BundleApp(app[..equals], Path.GetFileName(path)));
        }
        BundleManifest manifest = new(
            Option(args, "--name") ?? Path.GetFileName(folder),
            program,
            end >= 0 ? args[(end + 1)..] : [],
            int.Parse(Option(args, "--timeout") ?? "120", System.Globalization.CultureInfo.InvariantCulture),
            kind,
            Source: folder,
            Apps: apps.Count > 0 ? apps : null
        );
        TestManifest tests = built ?? SuiteBundle.ProgramManifest(manifest);
        File.Delete(output);
        using (FileStream file = File.Create(output))
            SuiteBundle.Write(folder, manifest, tests, file, appFolders);
        Console.WriteLine($"{output}: {tests.Tests.Count} tests ({kind})");
        return 0;
    }

    /// <summary>The manifest the build wrote into a program or assembly, or into the assembly beside an executable.</summary>
    private static TestManifest? ManifestOf(string program)
    {
        string assembly = program.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? program : Path.ChangeExtension(program, ".dll");
        return File.Exists(assembly) ? SuiteBundle.ReadAssembly(assembly) : null;
    }

    /// <summary>The server's computers, and what each is doing.</summary>
    private static async Task<int> ServerComputersAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        ServerInfo info = await client.Server.InfoAsync();
        string pools = string.Join(", ", info.Pools.Select(pool => $"{pool.Name} {pool.Running}/{pool.Max}"));
        Console.WriteLine(
            Spanish
                ? $"{info.Name} ({(info.Local ? "local" : "compartido")}), {info.User} ({info.Role}). Grupos de máquinas virtuales: {(pools.Length == 0 ? "ninguno" : pools)}"
                : $"{info.Name} ({(info.Local ? "local" : "shared")}), {info.User} ({info.Role}); pools: {pools}"
        );
        foreach (ServerComputer computer in await client.Server.ComputersAsync())
            Console.WriteLine(
                $"{computer.Name, -28} {computer.Kind, -4} {computer.State, -7} {computer.UsedBy}{(computer.Until is { } until ? (Spanish ? $" hasta {until:yyyy-MM-dd HH:mm}" : $" until {until:yyyy-MM-dd HH:mm}") : "")}{(computer.Live ? (Spanish ? " (en directo)" : " (live)") : "")}"
            );
        return 0;
    }

    /// <summary>Gets a machine from a pool by hand, gives one back, or saves a picture of a computer's desktop.</summary>
    private static async Task<int> MachineAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        switch (args[1])
        {
            case "get":
                string? memory = Option(args, "--memory");
                string? cpus = Option(args, "--cpus");
                string? disk = Option(args, "--disk");
                ServerPool pool =
                    (await client.Server.InfoAsync()).Pools.FirstOrDefault(each =>
                        string.Equals(each.Name, args[2], StringComparison.OrdinalIgnoreCase)
                    ) ?? throw new ArgumentException(Spanish ? $"El servidor no tiene ningún grupo de máquinas virtuales llamado \"{args[2]}\"." : $"The server has no pool \"{args[2]}\".");
                MachineSize? size =
                    memory is null && cpus is null && disk is null
                        ? null
                        : new MachineSize(
                            memory is null
                                ? pool.MemoryMb
                                : (int)(double.Parse(memory, System.Globalization.CultureInfo.InvariantCulture) * 1024),
                            cpus is null ? pool.Cpus : int.Parse(cpus, System.Globalization.CultureInfo.InvariantCulture),
                            disk is null ? pool.DiskGb : int.Parse(disk, System.Globalization.CultureInfo.InvariantCulture)
                        );
                ServerComputer got = await client.Server.GetComputerAsync(
                    args[2],
                    Array.IndexOf(args, "--keep") >= 0,
                    double.Parse(Option(args, "--hours") ?? "0", System.Globalization.CultureInfo.InvariantCulture),
                    size
                );
                Console.WriteLine($"{got.Name}: {got.State} until {got.Until:yyyy-MM-dd HH:mm}");
                break;
            case "release":
                await client.Server.ReleaseComputerAsync(args[2]);
                Console.WriteLine($"{args[2]} released");
                break;
            case "screenshot":
                await File.WriteAllBytesAsync(args[3], await client.Server.ScreenshotAsync(args[2]));
                Console.WriteLine(args[3]);
                break;
        }
        return 0;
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

    private static TestFilter? FilterOf(string[] args)
    {
        TestFilter filter = new(
            Options(args, "--test"),
            Options(args, "--tag"),
            Options(args, "--exclude-tag"),
            Options(args, "--scenario")
        );
        return filter.All ? null : filter;
    }

    /// <summary>The setup asked for: a saved one by <c>--setup</c>, or the computers given for this run alone.</summary>
    private static ServerSetup? SetupOf(string[] args, string name = "")
    {
        List<SetupVms> vms = [];
        foreach (string vm in Options(args, "--vm"))
        {
            int colon = vm.LastIndexOf(':');
            vms.Add(
                colon > 0
                    ? new SetupVms(vm[..colon], int.Parse(vm[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture))
                    : new SetupVms(vm, 1)
            );
        }
        List<ActorAssignment> actors =
        [
            .. Options(args, "--actor")
                .Select(each => each.IndexOf('=') > 0 ? each : throw new ArgumentException(Spanish ? $"El formato de --actor es actor=equipo. Valor recibido: {each}" : $"--actor takes actor=computer: {each}"))
                .GroupBy(each => each[..each.IndexOf('=')], StringComparer.OrdinalIgnoreCase)
                .Select(group => new ActorAssignment(group.Key, [.. group.Select(each => each[(each.IndexOf('=') + 1)..])])),
        ];
        bool here = Array.IndexOf(args, "--this") >= 0;
        List<string> computers = Options(args, "--computer");
        if (!here && vms.Count == 0 && computers.Count == 0 && actors.Count == 0)
            return null;
        return new ServerSetup(
            name,
            here,
            vms.Count > 0 ? vms : null,
            computers.Count > 0 ? computers : null,
            actors.Count > 0 ? actors : null
        );
    }

    private static RunRequest RequestOf(string[] args, string suite) =>
        new(
            suite,
            Option(args, "--version"),
            FilterOf(args),
            Option(args, "--setup"),
            Option(args, "--setup") is null
                ? SetupOf(args)
                    ?? throw new ArgumentException(Spanish ? $"Indica --setup o los equipos para la ejecución (--this, --vm, --computer).\n{Usage}" : $"Give --setup, or computers for the run (--this, --vm, --computer).\n{Usage}")
                : null,
            Option(args, "--timeout") is { } minutes ? int.Parse(minutes, System.Globalization.CultureInfo.InvariantCulture) : null,
            Option(args, "--recordings") is { } recordings
                ? Enum.Parse<ScreenRecordings>(recordings, ignoreCase: true)
                : ScreenRecordings.Never,
            Options(args, "--param") is { Count: > 0 } parameters ? RunParameters.Parse(parameters) : null,
            Option(args, "--speed") is { } speed ? SpeedOf(speed) : RunSpeed.Full,
            Option(args, "--apps") is { } apps ? AppWindowsOf(apps) : null,
            Retries: Option(args, "--retries") is { } retries ? int.Parse(retries, CultureInfo.InvariantCulture) : null,
            TestTimeoutSeconds: Option(args, "--test-timeout") is { } seconds ? int.Parse(seconds, CultureInfo.InvariantCulture) : null,
            FailFast: Array.IndexOf(args, "--fail-fast") >= 0,
            RerunFailed: Option(args, "--rerun-failed"),
            Video: Option(args, "--video") is { } video ? VideoSettings.Parse(video).ToString() : null
        );

    private static AppWindows AppWindowsOf(string name) =>
        Enum.TryParse(name, true, out AppWindows windows) && Enum.IsDefined(windows)
            ? windows
            : throw new ArgumentException(Spanish ? $"--apps admite background, front o headless. Valor recibido: \"{name}\"." : $"--apps takes background, front or headless, not \"{name}\".");

    private static RunSpeed SpeedOf(string name) =>
        Pace.Parse(name) ?? throw new ArgumentException(Spanish ? $"--speed admite full, watchable o slow. Valor recibido: \"{name}\"." : $"--speed takes full, watchable or slow, not \"{name}\".");

    /// <summary>Builds a test project into its suite's bundle, saying each step; the build writes to the console.</summary>
    private static async Task<(MemoryStream Bundle, TestManifest Tests, string Name)> BuildAsync(
        string project,
        string[] args,
        string platform,
        bool localFastPath = false
    )
    {
        int end = Array.IndexOf(args, "--");
        BuiltSuite built = await new TestProjects().BuildAsync(
            project,
            platform,
            end >= 0 ? args[(end + 1)..] : [],
            int.Parse(Option(args, "--timeout") ?? "120", System.Globalization.CultureInfo.InvariantCulture),
            Console.WriteLine,
            localFastPath: localFastPath
        );
        return (built.Bundle, built.Tests, built.Name);
    }

    private static void ShowTests(TestManifest tests)
    {
        Console.WriteLine(Spanish ? $"Pruebas ({tests.Kind}): {tests.Tests.Count}" : $"{tests.Tests.Count} tests ({tests.Kind}):");
        foreach (TestInfo test in tests.Tests)
            ShowTest(test);
    }

    private static void ShowTest(TestInfo test)
    {
        string actors = (test.Actors ?? []).Count == 0 ? "" : "  needs " + ActorPlan.Describe(test.Actors!);
        string tags = (test.Tags ?? []).Count == 0 ? "" : $"  [{string.Join(", ", test.Tags!)}]";
        Console.WriteLine($"  {test.Name}{tags}{actors}");
        if (test.Id != test.Name)
            Console.WriteLine($"      {test.Id}");
        if (test.Case is { } testCase)
            Console.WriteLine(Spanish ? $"      caso: {testCase}" : $"      case: {testCase}");
        if (test.Skip is { } skip)
            Console.WriteLine(Spanish ? $"      omitida: {skip}" : $"      skipped: {skip}");
        if (test.Explicit)
            Console.WriteLine(Spanish ? "      explícita: solo se ejecuta si se especifica su nombre" : "      explicit: runs only when named");
        if (test.Retries is { } retries)
            Console.WriteLine(Spanish ? $"      reintentos: {retries}" : $"      retries: {retries}");
        if (test.TimeoutSeconds is { } timeout)
            Console.WriteLine(Spanish ? $"      tiempo límite: {timeout} s" : $"      timeout: {timeout} s");
        foreach (TestParameter parameter in test.Parameters ?? [])
            Console.WriteLine(
                $"      --param {parameter.Name}={Values(parameter)}{(parameter.Description is { } about ? "  " + about : "")}"
            );
    }

    /// <summary>A parameter's values in words: "tcp|udp (tcp)", or its default alone when it takes any.</summary>
    private static string Values(TestParameter parameter) =>
        (parameter.Choices ?? []).Count > 0 ? $"{string.Join("|", parameter.Choices!)} ({parameter.Default})" : $"{parameter.Default}";

    private static void ShowPlan(RunPlan plan)
    {
        Console.WriteLine(
            Spanish
                ? $"{plan.Suite} {plan.Version} en {plan.Setup}. Pruebas: {plan.Tests.Count}. Equipos necesarios: {plan.ComputersNeeded}. Equipos seleccionados: {(plan.Computers.Count == 0 ? "ninguno" : string.Join(", ", plan.Computers))}"
                : $"{plan.Tests.Count} {(plan.Tests.Count == 1 ? "test" : "tests")} of {plan.Suite} {plan.Version} on {plan.Setup}: "
                + $"{plan.ComputersNeeded} {(plan.ComputersNeeded == 1 ? "computer" : "computers")} needed, using {(plan.Computers.Count == 0 ? "none" : string.Join(", ", plan.Computers))}"
        );
        foreach (TestInfo test in plan.Tests)
            ShowTest(test);
        if (plan.Problem is not null)
            Console.WriteLine(Spanish ? $"No se puede ejecutar: {plan.Problem}" : $"It cannot run: {plan.Problem}");
    }

    /// <summary>
    /// Builds a test project, keeps it on the server as a version of its suite, and runs the tests chosen on a setup;
    /// waits, and says how each test went. With <c>--list</c>, only lists the project's tests; with <c>--plan</c>, says
    /// what the run would be.
    /// </summary>
    private static async Task<int> TestAsync(string[] args)
    {
        string project = Path.GetFullPath(args.Length > 1 ? args[1] : throw new ArgumentException(Usage));
        if (Array.IndexOf(args, "--list") >= 0)
        {
            TestManifest tests = await new TestProjects().ListTestsAsync(project);
            ShowTests(tests);
            return 0;
        }
        using ServerClient client = await SignInAsync(args);
        ServerInfo info = await client.Server.InfoAsync();
        string platform = Option(args, "--runtime") ?? (info.Platform.Length > 0 ? info.Platform : "win-x64");
        bool localFastPath = Option(args, "--server") is null && Option(args, "--runtime") is null;
        (MemoryStream bundle, TestManifest _, string name) = await BuildAsync(project, args, platform, localFastPath);
        await using (bundle)
        {
            Console.WriteLine(Spanish ? $"Enviando {bundle.Length / 1024 / 1024} MB a {client.Name}" : $"Sending {bundle.Length / 1024 / 1024} MB to {client.Name}");
            ServerSuite suite = await client.AddSuiteAsync(bundle);
            return await PlanAndRunAsync(client, args, RequestOf(args, suite.Name) with { Version = suite.Latest!.Version });
        }
    }

    /// <summary>Says what a run would be; then, unless only the plan was asked for, queues it and waits.</summary>
    private static async Task<int> PlanAndRunAsync(ServerClient client, string[] args, RunRequest request, bool wait = true)
    {
        RunPlan plan = await client.Server.PlanAsync(request);
        ShowPlan(plan);
        if ((plan.Parameters ?? []).Count > 0)
            Console.WriteLine(
                (Spanish ? "Con " : "With ") + string.Join(", ", plan.Parameters!.Select(parameter => RunParameters.Describe(parameter, request.Parameters)))
            );
        if (plan.Problem is not null)
            return 1;
        if (Array.IndexOf(args, "--plan") >= 0)
            return 0;
        ServerRun run = await client.Server.StartRunAsync(request);
        Console.WriteLine($"{run.Id}: {run.State}");
        return wait ? await WaitAsync(client, run, Option(args, "--junit")) : 0;
    }

    private static async Task<int> SubmitAsync(string[] args)
    {
        string bundle = args.Length > 1 ? args[1] : throw new ArgumentException(Usage);
        using ServerClient client = await SignInAsync(args);
        ServerSuite suite;
        await using (FileStream file = File.OpenRead(bundle))
            suite = await client.AddSuiteAsync(file);
        Console.WriteLine($"{suite.Name} {suite.Latest!.Version}: {suite.Latest.Tests} tests");
        return await PlanAndRunAsync(
            client,
            args,
            RequestOf(args, suite.Name) with
            {
                Version = suite.Latest.Version,
            },
            Array.IndexOf(args, "--wait") >= 0
        );
    }

    private static async Task<int> RunSuiteAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        return await PlanAndRunAsync(
            client,
            args,
            RequestOf(args, args[1]),
            Array.IndexOf(args, "--wait") >= 0 || Option(args, "--junit") is not null
        );
    }

    private static async Task<int> SuitesAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        foreach (ServerSuite suite in await client.Server.SuitesAsync())
        {
            SuiteVersion latest = suite.Latest!;
            string tests = Spanish ? (latest.Tests == 1 ? "prueba" : "pruebas") : "tests";
            string versions = Spanish ? (suite.Versions.Count == 1 ? "versión" : "versiones") : "versions";
            string computers = !Spanish ? ActorPlan.Computers(latest.ComputersNeeded, latest.ComputersUsable)
                : latest.ComputersUsable > latest.ComputersNeeded ? $"de {latest.ComputersNeeded} a {latest.ComputersUsable} equipos"
                : latest.ComputersNeeded == 1 ? "1 equipo" : $"{latest.ComputersNeeded} equipos";
            Console.WriteLine(
                $"{suite.Name, -32} {latest.Version, -8} {latest.Kind, -9} {latest.Tests, 4} {tests}  {computers}  {latest.Added:yyyy-MM-dd HH:mm} {latest.AddedBy}  ({suite.Versions.Count} {versions})"
            );
        }
        return 0;
    }

    private static async Task<int> TestsAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        IReadOnlyList<TestInfo> tests = await client.Server.TestsAsync(args[1], Option(args, "--version"));
        foreach (TestInfo test in tests)
            ShowTest(test);
        return 0;
    }

    private static async Task<int> DeleteSuiteAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        string? version = Option(args, "--version");
        await client.Server.DeleteSuiteAsync(args[1], version);
        Console.WriteLine(Spanish ? (version is null ? "Suite de pruebas eliminada." : "Versión eliminada.") : "Deleted.");
        return 0;
    }

    private static async Task<int> SetupsAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        foreach (ServerSetup setup in await client.Server.SetupsAsync())
        {
            string actors = string.Join(
                "; ",
                (setup.Actors ?? []).Select(actor => $"{actor.Actor} on {string.Join(", ", actor.Computers)}")
            );
            Console.WriteLine(
                $"{setup.Name, -24} {setup.Describe()}{(actors.Length > 0 ? "  (" + actors + ")" : "")}{(setup.ReservedBy is { } run ? (Spanish ? "  en uso por " : "  in use by ") + run : "")}"
            );
        }
        return 0;
    }

    private static async Task<int> SetupAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        if (args[1] == "delete")
        {
            await client.Server.DeleteSetupAsync(args[2]);
            Console.WriteLine(Spanish ? "Configuración eliminada." : "Deleted.");
            return 0;
        }
        ServerSetup setup =
            SetupOf(args, args[2])
            ?? throw new ArgumentException(Spanish ? $"Indica los equipos con --this, --vm grupo[:cantidad] o --computer nombre.\n{Usage}" : $"Give its computers: --this, --vm pool[:count], --computer name.\n{Usage}");
        ServerSetup saved = await client.Server.SaveSetupAsync(setup);
        Console.WriteLine($"{saved.Name}: {saved.Describe()}");
        return 0;
    }

    private static async Task<int> ResultsAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        ShowResults(await client.Server.RunTestsAsync(args[1]));
        return 0;
    }

    /// <summary>What a test that ran more than once says: "passed on attempt 2", "failed on attempt 3".</summary>
    private static string AttemptNote(RunTest test) =>
        test.Attempt > 1 && test.Outcome is "Passed" or "Failed"
            ? Spanish ? $"  {(test.Outcome == "Passed" ? "superada" : "fallida")} en el intento {test.Attempt}"
                : $"  {test.Outcome.ToLowerInvariant()} on attempt {test.Attempt.ToString(CultureInfo.InvariantCulture)}"
            : "";

    private static void ShowResults(IReadOnlyList<RunTest> tests)
    {
        foreach (RunTest test in tests)
        {
            string actors = string.Join("; ", (test.Actors ?? []).Select(actor => $"{actor.Actor}: {string.Join(", ", actor.Computers)}"));
            Console.WriteLine(
                $"  {test.Outcome, -8} {test.Name}{(test.DurationMs > 0 ? $" ({test.DurationMs / 1000:0.0} s)" : "")}{AttemptNote(test)}{(actors.Length > 0 ? "  " + actors : "")}"
            );
            if (test.Error is { } error)
                Console.WriteLine($"           {(test.Outcome == "Skipped" ? (Spanish ? "omitida: " : "skipped: ") : "")}{error.Split('\n')[0]}");
        }
    }

    /// <summary>Waits for a run to end, reacting to push events from the server, then prints results and fetches JUnit; 0 when passed.</summary>
    private static async Task<int> WaitAsync(ServerClient client, ServerRun run, string? junit)
    {
        string shown = run.State;
        using SemaphoreSlim changed = new(0);
        ServerRun latest = run;
        void OnChanged(ServerRun updated)
        {
            if (updated.Id != run.Id)
                return;
            Volatile.Write(ref latest, updated);
            try
            {
                changed.Release();
            }
            catch (ObjectDisposedException) { }
        }
        client.RunChanged += OnChanged;
        try
        {
            while (!run.Finished)
            {
                bool signaled = await changed.WaitAsync(TimeSpan.FromSeconds(5));
                if (signaled)
                {
                    run = Volatile.Read(ref latest);
                }
                else
                {
                    try
                    {
                        run = (await client.Server.RunsAsync()).First(each => each.Id == run.Id);
                    }
                    catch (Exception exception)
                        when (exception is StreamJsonRpc.ConnectionLostException or ObjectDisposedException or IOException)
                    {
                        throw new IOException(
                            Spanish ? $"La ejecución {run.Id} se ha interrumpido porque el servidor ha dejado de responder. Consulta el registro del servidor y vuelve a intentarlo cuando esté disponible."
                                : $"The server stopped answering while {run.Id} was {shown.ToLowerInvariant()}: the run ended with it. "
                                + "Its log says why; run it again once the server is back.",
                            exception
                        );
                    }
                }
                if (run.State != shown)
                    Console.WriteLine($"{run.Id}: {shown = run.State}");
            }
        }
        finally
        {
            client.RunChanged -= OnChanged;
        }
        Console.WriteLine($"{run.Id}: {run.State}{(run.Message is null ? "" : ": " + run.Message)}");
        ShowResults(await client.Server.RunTestsAsync(run.Id));
        if (junit is not null && (await client.Server.RunFilesAsync(run.Id)).Any(file => file.Path == "junit.xml"))
            await client.FetchAsync(run.Id, "junit.xml", junit);
        return run.State == "Passed" ? 0 : 1;
    }

    private static async Task<int> RunsAsync(string[] args)
    {
        using ServerClient client = await SignInAsync(args);
        foreach (ServerRun run in await client.Server.RunsAsync())
            Console.WriteLine(
                $"{run.Id}  {run.State, -11} {run.Setup, -16} {run.User, -12} {run.Name} {run.Version}{(run.Message is null ? "" : "  " + run.Message)}"
            );
        return 0;
    }

    private static async Task<int> CancelAsync(string[] args)
    {
        string id = args.Length > 1 ? args[1] : throw new ArgumentException(Usage);
        using ServerClient client = await SignInAsync(args);
        ServerRun run = await client.Server.CancelAsync(id);
        Console.WriteLine($"{run.Id}: {run.State}");
        return 0;
    }

    private static async Task<int> VideoQualityAsync(string[] args)
    {
        var settings = VideoSettings.Parse(args[2]);
        using ServerClient client = await SignInAsync(args);
        await client.Server.SetRunVideoQualityAsync(args[1], settings.ToString());
        Console.WriteLine(Spanish ? $"Se ha solicitado {settings} para todas las transmisiones y grabaciones de aplicaciones de {args[1]}." : $"Requested {settings} for all application streams and recordings in {args[1]}.");
        return 0;
    }

    private static async Task<int> SpeedAsync(string[] args)
    {
        RunSpeed speed = SpeedOf(args[2]);
        using ServerClient client = await SignInAsync(args);
        ServerRun run = await client.Server.SetSpeedAsync(args[1], speed);
        Console.WriteLine($"{run.Id}: {run.State}, {run.Speed} speed");
        return 0;
    }
}
