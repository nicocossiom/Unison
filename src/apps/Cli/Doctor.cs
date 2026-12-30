using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Protocol;

namespace Unison.Cli;

/// <summary>
/// <c>unison doctor</c>: checks what testing on a computer needs, one line each, and says what to do about each
/// problem: this program and the PATH, the Studio and the host installed, the desktop, the .NET SDK, the host's port, the
/// computer's own server and its virtual machine pools, and a shared server when one is given. Nothing is changed,
/// except that the computer's own server is started if it is not running, as any command would.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Doctor
{
    private static bool Spanish => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";

    private static int _problems;
    private static int _warnings;

    public static async Task<int> RunAsync(string[] args, Func<string[], Task<ServerClient>> signIn)
    {
        Version version = typeof(Doctor).Assembly.GetName().Version ?? new Version(0, 0);
        string program = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "unison.exe");
        foreach (ReadinessCheck check in await ComputerReadiness.CheckAsync(program, version, () => signIn([])))
            Say(check.Verdict, check.Text, check.Todo);
        await CheckSharedServerAsync(args, version, signIn);
        Console.WriteLine();
        Console.WriteLine(
            _problems > 0 ? (Spanish ? $"Problemas: {_problems}. Advertencias: {_warnings}." : $"{_problems} problem(s), {_warnings} warning(s).")
            : _warnings > 0 ? (Spanish ? $"Sin errores. Advertencias: {_warnings}." : $"No problems; {_warnings} warning(s).")
            : (Spanish ? "Todo listo." : "Everything is ready.")
        );
        return _problems > 0 ? 1 : 0;
    }

    private static void Say(ReadinessVerdict verdict, string what, string? todo = null)
    {
        if (verdict == ReadinessVerdict.Problem)
            _problems++;
        if (verdict == ReadinessVerdict.Warning)
            _warnings++;
        string mark = verdict switch
        {
            ReadinessVerdict.Ok => "ok  ",
            ReadinessVerdict.Note => "    ",
            ReadinessVerdict.Warning => "warn",
            _ => "FAIL",
        };
        Console.WriteLine($"{mark}  {what}");
        if (todo is not null)
            Console.WriteLine($"      {todo}");
    }

    /// <summary>A shared server, when given: it answers, speaks a protocol this program speaks, and signs in.</summary>
    private static async Task CheckSharedServerAsync(string[] args, Version version, Func<string[], Task<ServerClient>> signIn)
    {
        List<string> given = [.. args.Skip(1)];
        if (!given.Contains("--server") && Environment.GetEnvironmentVariable("UNISON_SERVER") is { Length: > 0 } server)
        {
            given.AddRange(["--server", server]);
            foreach (
                (string option, string variable) in new[]
                {
                    ("--user", "UNISON_USER"),
                    ("--fingerprint", "UNISON_FINGERPRINT"),
                }
            )
                if (!given.Contains(option) && Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value)
                    given.AddRange([option, value]);
        }
        int at = given.IndexOf("--server");
        if (at < 0 || at + 1 >= given.Count || Directory.Exists(given[at + 1]))
            return;
        string address = given[at + 1];
        try
        {
            using ServerClient client = await signIn([.. given]);
            ServerInfo info = await client.Server.InfoAsync();
            Say(
                ReadinessVerdict.Ok,
                (Spanish ? $"{info.Name} ({address}, versión {info.Version}, protocolo {ServerProtocol.Range.Current}) responde. Sesión iniciada como {info.User} ({info.Role})." : $"{info.Name} ({address}, version {info.Version}, protocol {ServerProtocol.Range.Current}) answers; signed in as {info.User} ({info.Role}).")
            );
            if (info.Role == Roles.Viewer)
                Say(
                    ReadinessVerdict.Warning,
                    (Spanish ? "Tu rol de observador te permite ver las ejecuciones, pero no iniciarlas." : "As a viewer you can look at runs but not start them."),
                    (Spanish ? $"Pide al administrador del servidor que ejecute unison user --folder <carpeta> --name {info.User} --role tester --keep-password" : $"Ask the server's administrator to run on it: unison user --folder <its folder> --name {info.User} --role tester --keep-password")
                );
        }
        catch (ServerProtocolException exception)
        {
            Say(
                ReadinessVerdict.Problem,
                exception.Message,
                exception.ServerIsOlder
                    ? (Spanish ? "Pide al administrador que ejecute unison server install en el servidor con la última versión de Studio." : "Ask its administrator to update it: unison server install, from the newest Studio's unison, on its computer.")
                    : (Spanish ? $"Actualiza este programa con el instalador de Studio de {UnisonReleases.Page}." : $"The Studio's installer from {UnisonReleases.Page} updates this program.")
            );
        }
        catch (Exception exception)
            when (exception
                    is IOException
                        or TimeoutException
                        or SocketException
                        or InvalidOperationException
                        or UnauthorizedAccessException
                        or System.Security.Authentication.AuthenticationException
                        or StreamJsonRpc.RemoteInvocationException
            )
        {
            Say(
                ReadinessVerdict.Problem,
                (Spanish ? $"No se puede utilizar el servidor {address}: {exception.Message}" : $"The server {address} cannot be used: {exception.Message}"),
                (Spanish ? $"Comprueba la dirección y el puerto del servidor, la conexión de red o VPN, el nombre de usuario, la contraseña (UNISON_PASSWORD) y la huella del certificado. Vuelve a intentarlo con unison computers --server {address} --user <usuario> --fingerprint <hex>" : $"Check its address and port, the network (VPN), your name and password (UNISON_PASSWORD) and its fingerprint, then try again: unison computers --server {address} --user <name> --fingerprint <hex>")
            );
        }
    }
}
