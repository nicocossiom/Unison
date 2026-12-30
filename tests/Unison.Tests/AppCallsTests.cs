using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Xunit;

namespace Unison.Tests;

/// <summary><c>unison app</c> with an app that closes the connection while a call is open.</summary>
public sealed class AppCallsTests
{
    private static string Cli
    {
        get
        {
            // tests/Unison.Tests/bin/<configuration>/<framework>/
            DirectoryInfo output = new(AppContext.BaseDirectory);
            string configuration = output.Parent!.Name;
            DirectoryInfo root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
            return Path.Combine(root.FullName, "src", "apps", "Cli", "bin", configuration, "net10.0", "unison.exe");
        }
    }

    /// <summary>A listener that reads what a driver sends and closes the connection without answering.</summary>
    private static (TcpListener Listener, Task Serving) AppThatDrops()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Task serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync();
                    byte[] request = new byte[4096];
                    _ = await client.GetStream().ReadAsync(request);
                }
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException)
            {
                // Stopped.
            }
        });
        return (listener, serving);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(int port, string arguments, string? input = null)
    {
        using Process cli = Process.Start(
            new ProcessStartInfo(Cli, $"app --port {port} {arguments}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        )!;
        if (input is not null)
            await cli.StandardInput.WriteLineAsync(input);
        cli.StandardInput.Close();
        Task<string> output = cli.StandardOutput.ReadToEndAsync();
        Task<string> error = cli.StandardError.ReadToEndAsync();
        try
        {
            await cli.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            cli.Kill(true);
            Assert.Fail("unison did not end.");
        }
        return (cli.ExitCode, await output, await error);
    }

    [Fact]
    public async Task Calls_from_arguments_or_stdin_end_with_a_plain_error_when_the_app_closes_the_connection()
    {
        (TcpListener listener, Task serving) = AppThatDrops();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<(int ExitCode, string Output, string Error)> directTask = RunAsync(port, "describe target=saveButton");
            Task<(int ExitCode, string Output, string Error)> stdinTask = RunAsync(
                port,
                "--stdin",
                """{"call":"describe","params":{"target":"saveButton"}}"""
            );
            (int directCode, _, string directError) = await directTask;
            (int stdinCode, string stdinOutput, string stdinError) = await stdinTask;

            Assert.Equal(1, directCode);
            Assert.Contains("describe", directError);
            Assert.DoesNotContain("Unhandled exception", directError);

            Assert.Equal(1, stdinCode);
            Assert.Contains("\"ok\":false", stdinOutput);
            Assert.NotEmpty(stdinError);
            Assert.DoesNotContain("Unhandled exception", stdinError);
        }
        finally
        {
            listener.Stop();
            await serving;
        }
    }
}
