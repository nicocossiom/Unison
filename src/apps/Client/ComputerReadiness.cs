using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Client;

/// <summary>
/// Whether a computer is ready for testing: this program and the PATH, the Studio and the host installed, the desktop,
/// the .NET SDK, the host's port and protocol, the computer's own server and whether its virtual machine pools can start
/// machines, and the protocol of the apps running with an endpoint. Each check says what to do when it is not fine, with
/// the command to run where there is one. Nothing is changed, except that the computer's own server is started
/// if it is not running.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ComputerReadiness
{
    private static bool Spanish => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";

    /// <summary>Runs every check.</summary>
    /// <param name="program">The <c>unison</c> command line, which the PATH should find.</param>
    /// <param name="version">The command line's version.</param>
    /// <param name="connect">Connects to the computer's own server, starting it when needed.</param>
    public static async Task<IReadOnlyList<ReadinessCheck>> CheckAsync(string program, Version version, Func<Task<ServerClient>> connect)
    {
        List<ReadinessCheck> checks = [];
        Say(checks, ReadinessTopic.Program, ReadinessVerdict.Ok, $"unison {Short(version)}: {program}");
        CheckPath(checks, program, version);
        if (OperatingSystem.IsWindows())
        {
            await CheckInstalledAsync(checks);
            CheckDesktop(checks);
        }
        else
            Say(
                checks,
                ReadinessTopic.Desktop,
                ReadinessVerdict.Note,
                (Spanish ? "Este equipo puede ejecutar el servidor y controlar equipos de laboratorio y máquinas virtuales. Las pruebas de aplicaciones locales requieren Windows." : "Apps are tested on Windows only: this computer can run a server and drive lab computers and virtual machines.")
            );
        await CheckSdkAsync(checks);
        await CheckHostAsync(checks);
        await CheckLocalServerAsync(checks, connect);
        await CheckEndpointsAsync(checks);
        return checks;
    }

    /// <summary>A version in as few parts as it has.</summary>
    public static string Short(Version version) => version.ToString(version.Revision > 0 ? 4 : 3);

    private static void Say(
        List<ReadinessCheck> checks,
        ReadinessTopic topic,
        ReadinessVerdict verdict,
        string text,
        string? todo = null
    ) => checks.Add(new ReadinessCheck(topic, verdict, text, todo));

    private static Version? Parse(string? text) =>
        text is not null && Version.TryParse(text.Split('-', '+')[0], out Version? parsed) ? parsed : null;

    private static bool SameVersion(Version a, Version? b) =>
        b is not null && a.Major == b.Major && a.Minor == b.Minor && Math.Max(a.Build, 0) == Math.Max(b.Build, 0);

    // ---- This program -------------------------------------------------------------------------------------------------

    /// <summary>Whether the unison coding assistants and scripts find is this one.</summary>
    private static void CheckPath(List<ReadinessCheck> checks, string program, Version version)
    {
        string name = OperatingSystem.IsWindows() ? "unison.exe" : "unison";
        string? Find(string? path) =>
            (path ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(folder => Path.Combine(Environment.ExpandEnvironmentVariables(folder.Trim('"')), name))
                .FirstOrDefault(File.Exists);
        string? found = Find(Environment.GetEnvironmentVariable("PATH"));
        // What programs started from now on get: an installer's change reaches only those.
        string? fresh = Find(
            Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine)
                + Path.PathSeparator
                + Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User)
        );
        if (found is null && fresh is not null)
            Say(
                checks,
                ReadinessTopic.Path,
                ReadinessVerdict.Warning,
                (Spanish ? $"unison se añadió a PATH ({fresh}) después de abrir este terminal." : $"unison is on the PATH ({fresh}), but not yet for this terminal: it was installed after it started."),
                (Spanish ? "Abre un terminal nuevo y reinicia los asistentes de programación que estaban abiertos durante la instalación." : "Open a new terminal, and restart coding assistants started before the install.")
            );
        else if (found is null)
            Say(
                checks,
                ReadinessTopic.Path,
                ReadinessVerdict.Warning,
                (Spanish ? "unison no está en PATH. Los asistentes de programación no pueden iniciar el servidor MCP y los scripts no pueden ejecutar unison." : "unison is not on the PATH: coding assistants cannot start its MCP server, nor scripts call it."),
                (Spanish ? $"Descarga Unison.Studio-Setup.exe desde {UnisonReleases.Page} e instala Studio para añadir unison a PATH." : $"Install the Studio (Unison.Studio-Setup.exe from {UnisonReleases.Page}): its installer adds it.")
            );
        else if (string.Equals(Path.GetFullPath(found), Path.GetFullPath(program), StringComparison.OrdinalIgnoreCase))
            Say(checks, ReadinessTopic.Path, ReadinessVerdict.Ok, (Spanish ? "PATH apunta a esta instalación de unison." : "It is the unison on the PATH."));
        else
        {
            Version? theirs = Parse(FileVersionInfo.GetVersionInfo(found).FileVersion);
            Say(
                checks,
                ReadinessTopic.Path,
                SameVersion(version, theirs) ? ReadinessVerdict.Note : ReadinessVerdict.Warning,
                (Spanish ? $"Otra instalación de unison tiene prioridad en PATH: {found}{(theirs is null ? "" : $" ({Short(theirs)})")}." : $"The PATH finds another unison first: {found}{(theirs is null ? "" : $" ({Short(theirs)})")}."),
                SameVersion(version, theirs)
                    ? null
                    : (Spanish ? $"Los asistentes de programación y los scripts usan esa instalación. Actualízala o coloca esta carpeta antes en PATH ({Path.GetDirectoryName(program)}). Para ver todas las instalaciones, ejecuta where.exe unison." : $"Coding assistants and scripts use that one: update it, or put this one's folder ({Path.GetDirectoryName(program)}) first. where.exe unison lists every one.")
            );
        }
    }

    /// <summary>The Studio and the host installed for this user, and whether a newer Studio is out.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task CheckInstalledAsync(List<ReadinessCheck> checks)
    {
        foreach ((string id, string name) in new[] { ("Unison.Studio", "Studio"), ("Unison.Host", "Host") })
        {
            using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{id}"
            );
            string? installed = key?.GetValue("DisplayVersion") as string;
            if (installed is null)
                Say(
                    checks,
                    ReadinessTopic.Installed,
                    ReadinessVerdict.Note,
                    name == "Studio"
                        ? (Spanish ? "Studio no está instalado para este usuario." : "The Studio is not installed for this user.")
                        : (Spanish ? "El Host no está instalado. Para permitir el control remoto, abre el Host incluido en Studio." : "The Host is not installed: other computers cannot drive this one unless the Studio's host runs."),
                    name == "Studio"
                        ? (Spanish ? $"Usa Unison.Studio-Setup.exe de {UnisonReleases.Page} para instalarlo." : $"Unison.Studio-Setup.exe from {UnisonReleases.Page} installs it.")
                        : (Spanish ? $"Si necesitas acceso remoto, descarga y ejecuta Unison.Host-Setup.exe desde {UnisonReleases.Page}." : $"Unison.Host-Setup.exe from {UnisonReleases.Page} installs it, when other computers should drive this one.")
                );
            else if (name == "Studio" && Parse(installed) is { } have && await NewestStudioAsync() is { } newest && newest > have)
                Say(
                    checks,
                    ReadinessTopic.Installed,
                    ReadinessVerdict.Warning,
                    (Spanish ? $"Tienes instalada la versión {installed} de Studio. Ya está disponible la versión {Short(newest)}." : $"Studio {installed} installed; {Short(newest)} is out."),
                    (Spanish ? "Para actualizar Studio, ve a Configuración → Actualizaciones o descarga Unison.Studio-Setup.exe desde " : "Open the Studio: it updates itself (Settings, Updates), or Unison.Studio-Setup.exe from ")
                        + UnisonReleases.Page
                        + "."
                );
            else
                Say(checks, ReadinessTopic.Installed, ReadinessVerdict.Ok, Spanish ? $"{name} {installed} instalado." : $"{name} {installed} installed.");
        }
    }

    /// <summary>The newest Studio in its update feed; null when it cannot be read, as without the network.</summary>
    private static async Task<Version?> NewestStudioAsync()
    {
        string source = Environment.GetEnvironmentVariable("UNISON_UPDATES") is { Length: > 0 } given
            ? given
            : UnisonReleases.StudioUpdates;
        if (string.IsNullOrWhiteSpace(source))
            return null;
        try
        {
            string json = source.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? await Web.GetStringAsync($"{source.TrimEnd('/')}/releases.win.json")
                : await File.ReadAllTextAsync(Path.Combine(source, "releases.win.json"));
            using System.Text.Json.JsonDocument feed = System.Text.Json.JsonDocument.Parse(json);
            return feed
                .RootElement.GetProperty("Assets")
                .EnumerateArray()
                .Select(asset => Parse(asset.GetProperty("Version").GetString()))
                .Where(each => each is not null)
                .Max();
        }
        catch (Exception exception)
            when (exception
                    is System.Net.Http.HttpRequestException
                        or TaskCanceledException
                        or IOException
                        or UnauthorizedAccessException
                        or System.Text.Json.JsonException
                        or KeyNotFoundException
                        or InvalidOperationException
            )
        {
            return null;
        }
    }

    private static readonly System.Net.Http.HttpClient Web = new() { Timeout = TimeSpan.FromSeconds(5) };

    // ---- The desktop and the SDK --------------------------------------------------------------------------------------

    /// <summary>A signed-in desktop to show apps on, unlocked.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CheckDesktop(List<ReadinessCheck> checks)
    {
        int session = Process.GetCurrentProcess().SessionId;
        if (session == 0)
        {
            Say(
                checks,
                ReadinessTopic.Desktop,
                ReadinessVerdict.Problem,
                (Spanish ? "No hay un escritorio disponible. Las aplicaciones de la sesión 0 (servicio o terminal remoto) no pueden mostrar ventanas." : "No desktop: this runs in session 0 (a service, or a remote shell), where apps show nothing."),
                (Spanish ? "Ejecuta las pruebas desde el escritorio del usuario que ha iniciado sesión o usa un servidor que abra el Host en ese escritorio." : "Run tests from the signed-in user's desktop, or through a server, which starts a host there.")
            );
            return;
        }
        IntPtr desktop = OpenInputDesktop(0, false, SwitchDesktop);
        if (desktop == IntPtr.Zero)
            Say(
                checks,
                ReadinessTopic.Desktop,
                ReadinessVerdict.Warning,
                (Spanish ? "El escritorio está bloqueado. Las pruebas esperarán a que se desbloquee." : "The desktop is locked: tests wait until it is unlocked."),
                (Spanish ? "Desbloquéalo y evita que se bloquee mientras se ejecutan las pruebas." : "Unlock it, and keep it from locking while tests run.")
            );
        else
        {
            CloseDesktop(desktop);
            Say(checks, ReadinessTopic.Desktop, ReadinessVerdict.Ok, (Spanish ? $"Escritorio de {Environment.UserName} desbloqueado." : $"Desktop of {Environment.UserName}, unlocked."));
        }
    }

    /// <summary>The .NET SDK test projects build with.</summary>
    private static async Task CheckSdkAsync(List<ReadinessCheck> checks)
    {
        const int Needed = 10;
        string output;
        try
        {
            output = await Output("dotnet", "--list-sdks");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Say(
                checks,
                ReadinessTopic.Sdk,
                ReadinessVerdict.Warning,
                (Spanish ? "Para compilar proyectos de pruebas en este equipo necesitas el SDK de .NET." : "The .NET SDK is not installed: test projects cannot be built here."),
                (Spanish ? $"Para crear y compilar pruebas, ejecuta winget install Microsoft.DotNet.SDK.{Needed}. No hace falta para ejecutarlas en un servidor." : $"To write and build tests: winget install Microsoft.DotNet.SDK.{Needed}. Running them through a server needs nothing more.")
            );
            return;
        }
        Version? newest = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Parse(line.Split(' ')[0].Trim()))
            .Where(each => each is not null)
            .Max();
        if (newest is null || newest.Major < Needed)
            Say(
                checks,
                ReadinessTopic.Sdk,
                ReadinessVerdict.Warning,
                (Spanish ? $"Último SDK de .NET instalado: {(newest is null ? "ninguno" : newest.ToString())}. Los proyectos de pruebas (dotnet new unison-uitest) usan .NET {Needed}." : $"The newest .NET SDK is {(newest is null ? "none" : newest.ToString())}: test projects (dotnet new unison-uitest) target .NET {Needed}."),
                $"winget install Microsoft.DotNet.SDK.{Needed}"
            );
        else
            Say(checks, ReadinessTopic.Sdk, ReadinessVerdict.Ok, $".NET SDK {newest}.");
    }

    // ---- The host and the servers -------------------------------------------------------------------------------------

    /// <summary>
    /// Whether a host listens here, for other computers to drive this one's apps, and speaks a protocol this program's
    /// driver speaks: its greeting has its current number, and nothing more is said to it.
    /// </summary>
    private static async Task CheckHostAsync(List<ReadinessCheck> checks)
    {
        if (!await AnswersAsync("127.0.0.1", HostProtocol.DefaultPort))
        {
            Say(
                checks,
                ReadinessTopic.Host,
                ReadinessVerdict.Note,
                (Spanish ? $"No hay ningún Host a la escucha en el puerto {HostProtocol.DefaultPort}. Solo lo necesitas para controlar aplicaciones desde otro equipo." : $"No host listens on port {HostProtocol.DefaultPort}: needed only when other computers drive apps here."),
                (Spanish ? "Si necesitas acceso remoto, abre Unison Host en el menú Inicio. Se incluye en los instaladores de Studio y del Host." : "Start Unison Host from the Start menu when they should (the Studio's installer and the host's have it).")
            );
            return;
        }
        int? current = await HostGreetingAsync(HostProtocol.DefaultPort);
        string? mismatch = current is null
            ? null
            : ProtocolText.Mismatch(
                HostProtocol.Range,
                new ProtocolRange(current.Value, 0),
                (Spanish ? $"El Host del puerto {HostProtocol.DefaultPort}" : $"The host on port {HostProtocol.DefaultPort}"),
                Spanish ? "el Host" : "it",
                Spanish ? "este programa" : "this program"
            );
        if (mismatch is not null)
            Say(
                checks,
                ReadinessTopic.Host,
                ReadinessVerdict.Warning,
                mismatch,
                (Spanish ? $"Usa Unison.Host-Setup.exe o el instalador de Studio de {UnisonReleases.Page} para actualizarlo." : $"Unison.Host-Setup.exe (or the Studio's installer, which has the host) from {UnisonReleases.Page} updates it.")
            );
        else
            Say(
                checks,
                ReadinessTopic.Host,
                ReadinessVerdict.Ok,
                (Spanish ? $"El Host está a la escucha en el puerto {HostProtocol.DefaultPort}{(current is null ? "" : $" (protocolo {current})")}. Otros equipos pueden controlar las aplicaciones de este equipo." : $"A host listens on port {HostProtocol.DefaultPort}{(current is null ? "" : $" (protocol {current})")}: other computers can drive apps here.")
            );
    }

    /// <summary>
    /// This computer's own server: it starts, speaks a protocol this program speaks (connecting checks it), and whether
    /// its pools can start machines.
    /// </summary>
    private static async Task CheckLocalServerAsync(List<ReadinessCheck> checks, Func<Task<ServerClient>> connect)
    {
        ServerClient client;
        try
        {
            client = await connect();
            ServerInfo info = await client.Server.InfoAsync();
            Say(
                checks,
                ReadinessTopic.Server,
                ReadinessVerdict.Ok,
                (Spanish ? $"El servidor local responde ({info.Version}, protocolo {ServerProtocol.Range.Current})." : $"This computer's own server answers ({info.Version}, protocol {ServerProtocol.Range.Current}).")
            );
        }
        catch (ServerProtocolException exception)
        {
            Say(
                checks,
                ReadinessTopic.Server,
                ReadinessVerdict.Problem,
                exception.Message,
                exception.ServerIsOlder
                    ? (Spanish ? "Sigue en ejecución una versión anterior del servidor local. Ejecuta Stop-Process -Name Unison.Server para detenerla. El próximo comando iniciará la versión incluida en este programa." : "An older server of this computer still runs: Stop-Process -Name Unison.Server, and the next command starts this program's.")
                    : (Spanish ? $"Este programa es anterior al servidor activo. Actualízalo con el instalador de Studio de {UnisonReleases.Page}." : $"This program is older than the server running: the Studio's installer from {UnisonReleases.Page} updates it.")
            );
            return;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or SocketException or InvalidOperationException)
        {
            Say(
                checks,
                ReadinessTopic.Server,
                ReadinessVerdict.Problem,
                (Spanish ? $"No se ha podido iniciar el servidor local: {exception.Message}" : $"This computer's own server does not start: {exception.Message}"),
                (Spanish ? "Consulta el registro: " : "Its log: ") + $"Get-Content \"{Path.Combine(LocalServer.DefaultFolder, "server.log")}\" -Tail 40"
            );
            return;
        }
        using (client)
        {
            IReadOnlyList<PoolCheck> pools;
            try
            {
                pools = await client.Server.CheckPoolsAsync();
            }
            catch (StreamJsonRpc.RemoteRpcException exception)
            {
                Say(
                    checks,
                    ReadinessTopic.Pool,
                    ReadinessVerdict.Warning,
                    (Spanish ? $"No se han podido comprobar los grupos de máquinas virtuales: {exception.Message}" : $"Its pools cannot be checked: {exception.Message}"),
                    (Spanish ? "Consulta el registro: " : "Its log: ") + $"Get-Content \"{Path.Combine(LocalServer.DefaultFolder, "server.log")}\" -Tail 40"
                );
                return;
            }
            if (pools.Count == 0)
                Say(
                    checks,
                    ReadinessTopic.Server,
                    ReadinessVerdict.Note,
                    (Spanish ? "No hay grupos de máquinas virtuales configurados. Solo puedes ejecutar pruebas en este escritorio o en equipos del laboratorio." : "It has no virtual machine pool: tests run on this desktop or lab computers only."),
                    (Spanish ? "Para ejecutar las pruebas en una instalación limpia de Windows, crea una plantilla (unison vm template) en %LocalAppData%\\Unison-VM\\templates." : "To run on clean Windows machines, build a template (unison vm template) into %LocalAppData%\\Unison-VM\\templates.")
                );
            foreach (PoolCheck pool in pools)
            {
                if (pool.Problem is null)
                    Say(checks, ReadinessTopic.Pool, ReadinessVerdict.Ok, (Spanish ? $"El grupo {pool.Pool} ({pool.Provider}) puede iniciar máquinas virtuales." : $"Pool {pool.Pool} ({pool.Provider}) can start machines."));
                else
                    Say(
                        checks,
                        ReadinessTopic.Pool,
                        ReadinessVerdict.Problem,
                        (Spanish ? $"El grupo {pool.Pool} ({pool.Provider}) no puede iniciar máquinas virtuales: {pool.Problem}" : $"Pool {pool.Pool} ({pool.Provider}) cannot start machines: {pool.Problem}"),
                        (Spanish ? $"Consulta la plantilla en el archivo server.json de {LocalServer.DefaultFolder}. Ejecuta unison vm try --template <carpeta> --provider {pool.Provider} para comprobar el arranque." : $"Its server.json in {LocalServer.DefaultFolder} names its template; unison vm try --template <that folder> --provider {pool.Provider} starts one and shows why it does not.")
                    );
            }
        }
    }

    // ---- The apps running ---------------------------------------------------------------------------------------------

    /// <summary>The apps running with an endpoint, each speaking a protocol this program's driver speaks.</summary>
    private static async Task CheckEndpointsAsync(List<ReadinessCheck> checks)
    {
        IReadOnlyList<RunningApp> running = EndpointRegistry.Running();
        if (running.Count == 0)
        {
            Say(checks, ReadinessTopic.Endpoints, ReadinessVerdict.Note, (Spanish ? "No hay ninguna aplicación en ejecución con un endpoint de automatización." : "No app with an automation endpoint runs now."));
            return;
        }
        foreach (RunningApp app in running)
        {
            EndpointInfo? info = await HelloAsync(app.Port);
            if (info is null)
            {
                Say(
                    checks,
                    ReadinessTopic.Endpoints,
                    ReadinessVerdict.Note,
                    (Spanish ? $"{app.App} (puerto {app.Port}) no responde. Es posible que aún se esté iniciando o que esté ocupada." : $"{app.App} (port {app.Port}) does not answer: it may be starting, or busy.")
                );
                continue;
            }
            string? mismatch = ProtocolText.Mismatch(
                ProtocolInfo.Range,
                info.Protocol,
                (Spanish ? $"El endpoint de {app.App} (puerto {app.Port})" : $"The endpoint of {app.App} (port {app.Port})"),
                (Spanish ? "el paquete Unison.Endpoint de la aplicación" : "the app's Unison.Endpoint package"),
                Spanish ? "este programa" : "this program"
            );
            if (mismatch is null)
                Say(
                    checks,
                    ReadinessTopic.Endpoints,
                    ReadinessVerdict.Ok,
                    (Spanish ? $"{app.App} se ejecuta con un endpoint (puerto {app.Port}, protocolo {info.Protocol!.Current})." : $"{app.App} runs with an endpoint (port {app.Port}, protocol {info.Protocol!.Current}).")
                );
            else
                Say(
                    checks,
                    ReadinessTopic.Endpoints,
                    ReadinessVerdict.Warning,
                    mismatch,
                    info.Protocol is null || info.Protocol.Current < ProtocolInfo.Range.Minimum
                        ? (Spanish ? "En el proyecto de la aplicación, ejecuta dotnet add package Unison.Endpoint.WinForms (o Unison.Endpoint.Avalonia) y vuelve a compilar." : "In the app's project: dotnet add package Unison.Endpoint.WinForms (or .Avalonia), then rebuild it.")
                        : (Spanish ? $"Este programa es anterior al endpoint de la aplicación. Actualízalo con el instalador de Studio de {UnisonReleases.Page}." : $"This program is older than the app's endpoint: the Studio's installer from {UnisonReleases.Page} updates it.")
                );
        }
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    /// <summary>The current protocol in the greeting of the host on a port of this computer; null when it gives none.</summary>
    private static async Task<int?> HostGreetingAsync(int port)
    {
        using TcpClient client = new();
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(3));
        try
        {
            await client.ConnectAsync("127.0.0.1", port, limit.Token);
            // Only its greeting is read, and nothing is sent: its certificate does not need checking.
            using SslStream tls = new(client.GetStream(), false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = "127.0.0.1", EnabledSslProtocols = SslProtocols.Tls12 },
                limit.Token
            );
            string[] greeting = (await HostProtocol.ReadLineAsync(tls, limit.Token)).Split(' ');
            return greeting.Length >= 2 && greeting[0] == HostProtocol.Greeting && int.TryParse(greeting[1], out int current)
                ? current
                : null;
        }
        catch (Exception exception)
            when (exception is IOException or SocketException or OperationCanceledException or AuthenticationException)
        {
            return null;
        }
    }

    /// <summary>What the endpoint on a port of this computer says of itself; null when it does not answer.</summary>
    private static async Task<EndpointInfo?> HelloAsync(int port)
    {
        using TcpClient client = new();
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(3));
        try
        {
            await client.ConnectAsync("127.0.0.1", port, limit.Token);
            NetworkStream stream = client.GetStream();
            using JsonRpc rpc = new(new HeaderDelimitedMessageHandler(stream, stream, Rpc.Formatter()));
            IUiAutomation ui = Rpc.Proxy<IUiAutomation>(
                rpc,
                new JsonRpcProxyOptions
                {
                    MethodNameTransform = CommonMethodNameTransforms.Prepend(ProtocolInfo.Prefix(ProtocolInfo.UiService)),
                }
            );
            rpc.StartListening();
            return await ui.HelloAsync(limit.Token);
        }
        catch (Exception exception)
            when (exception is IOException or SocketException or OperationCanceledException or RemoteRpcException or ConnectionLostException
            )
        {
            return null;
        }
    }

    private static async Task<bool> AnswersAsync(string address, int port)
    {
        using TcpClient probe = new();
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(2));
        try
        {
            await probe.ConnectAsync(address, port, limit.Token);
            return true;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<string> Output(string program, string arguments)
    {
        ProcessStartInfo start = new(program, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(start) ?? throw new System.ComponentModel.Win32Exception(Spanish ? $"No se inició {program}." : $"{program} did not start.");
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = await process.StandardOutput.ReadToEndAsync();
        await error;
        await process.WaitForExitAsync();
        return output;
    }

    private const uint SwitchDesktop = 0x0100;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
}
