using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Server;
using StreamJsonRpc;
using Xunit;

namespace Unison.Tests;

public sealed class InstalledLocalHostTests
{
    [Fact]
    public async Task Reserves_stopped_and_running_installations_blocks_other_writers_and_cleans_only_its_run()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"unison-local-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        string executable = CopyHost(folder);
        string settings = Path.Combine(folder, "host.json");
        string installedFiles = Path.Combine(folder, "ordinary-files");
        string runFolder = Path.Combine(folder, "run");
        int port = FreePort();
        File.WriteAllText(
            settings,
            JsonSerializer.Serialize(
                new
                {
                    port,
                    key = HostFixture.Key,
                    files = installedFiles,
                }
            )
        );
        string sample = HostFixture.Sample;
        using Process current = Process.GetCurrentProcess();
        using CancellationTokenSource limit = new(TimeSpan.FromMinutes(2));
        Process? installed = null;
        int starts = 0;
        Process Start()
        {
            starts++;
            ProcessStartInfo start = new(executable) { UseShellExecute = false, CreateNoWindow = true };
            foreach (string argument in new[] { "--console", "--settings", settings })
                start.ArgumentList.Add(argument);
            return installed = Process.Start(start)!;
        }
        Task<InstalledLocalHost> Prepare(string? key = null, string? run = null) =>
            InstalledLocalHost.PrepareAsync(
                executable,
                settings,
                current.SessionId,
                key,
                [new AppDeployment("run-sample", Path.GetDirectoryName(sample)!, Path.GetFileName(sample), [])],
                run ?? runFolder,
                _ => { },
                limit.Token,
                _ => Process.GetProcessById(Start().Id)
            );

        try
        {
            // Part 1: stopped installation is started, reserved, blocks other writers, and cleans only its run.
            using Process unrelated = Programs.Launch(
                sample,
                "",
                Path.GetDirectoryName(sample)!,
                new System.Collections.Generic.Dictionary<string, string> { [ProtocolInfo.EnabledVariable] = "0" },
                AppWindows.Background,
                null,
                minimized: true
            );
            try
            {
                await using AutomationSession driver = Session();
                await using AutomationSession other = Session();
                Computer otherComputer;
                int appId;
                int helperId;
                string fingerprint;
                await using (InstalledLocalHost reservation = await Prepare())
                {
                    fingerprint = reservation.Ready.Fingerprint;
                    Assert.Equal(1, starts);
                    InvalidOperationException reserved = await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
                    Assert.Contains("busy", reserved.Message);

                    Computer computer = await driver.ConnectAsync(
                        reservation.Ready.Address,
                        reservation.Ready.Key,
                        limit.Token,
                        fingerprint
                    );
                    Assert.Contains(await computer.CatalogueAsync(limit.Token), app => app.Name == "run-sample");
                    using (MemoryStream input = new(Encoding.UTF8.GetBytes("run input")))
                        await computer.WriteFileAsync("input.txt", input, limit.Token);
                    Assert.Equal("run input", File.ReadAllText(Path.Combine(runFolder, "this-files", "input.txt")));
                    Assert.False(File.Exists(Path.Combine(installedFiles, "input.txt")));
                    appId = (await computer.LaunchAsync("run-sample", cancellation: limit.Token)).ProcessId;
                    helperId = (
                        await computer.StartProgramAsync(
                            "run-sample",
                            [ProtocolInfo.WindowsOption, "background"],
                            cancellation: limit.Token
                        )
                    ).ProcessId;
                    Assert.Contains(await computer.AppsAsync(cancellation: limit.Token), app => app.ProcessId == appId && app.Launched);
                    Assert.False(HasExited(helperId));

                    // Another driver may read while reserved, but cannot change the computer.
                    otherComputer = await other.ConnectAsync($"127.0.0.1:{port}", HostFixture.Key, limit.Token, fingerprint);
                    Assert.NotNull(await otherComputer.FilesAsync(".", cancellation: limit.Token));
                    Assert.NotNull(await otherComputer.AppsAsync(cancellation: limit.Token));
                    Assert.Empty(await otherComputer.NetworkFaultsAsync(limit.Token));
                    using MemoryStream content = new([1, 2, 3]);
                    await AssertReservedAsync(otherComputer.WriteFileAsync("a.txt", content, limit.Token));
                    await AssertReservedAsync(otherComputer.CutNetworkAsync(9));
                    await AssertReservedAsync(otherComputer.DumpAsync(Environment.ProcessId, "a.dmp", limit.Token));
                    await AssertReservedAsync(otherComputer.StartProgramAsync(HostFixture.Sample, cancellation: limit.Token));
                    Assert.False(File.Exists(Path.Combine(installedFiles, "a.txt")));
                }

                Assert.True(HasExited(appId));
                Assert.True(HasExited(helperId));
                Assert.False(unrelated.HasExited);
                Assert.False(installed!.HasExited);
                Assert.Equal(fingerprint, File.ReadAllText(HostProtocol.FingerprintFile(port)).Trim());

                // Once the reservation ends, the other driver can write to the ordinary files folder again.
                using (MemoryStream content = new([1, 2, 3]))
                    await otherComputer.WriteFileAsync("a.txt", content, limit.Token);
                Assert.True(File.Exists(Path.Combine(installedFiles, "a.txt")));
                Assert.DoesNotContain(await otherComputer.CatalogueAsync(limit.Token), app => app.Name == "run-sample");
                Assert.Equal(installedFiles, otherComputer.Info!.Files);

                // Part 2: already-running installation refuses wrong key and busy sessions, then reserves without restarting.
                InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare("wrong-key"));
                Assert.Contains("not this host's", refused.Message);
                InvalidOperationException busy = await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
                Assert.Contains("busy", busy.Message);
            }
            finally
            {
                if (!unrelated.HasExited)
                    unrelated.Kill();
            }

            // Disconnects ended above; reserving the already-running host succeeds without starting a second process.
            string secondRun = Path.Combine(folder, "run-2");
            await using (InstalledLocalHost second = await Prepare(run: secondRun))
            {
                Assert.Equal(1, starts);
                await using AutomationSession driver = Session();
                Computer computer = await driver.ConnectAsync(
                    second.Ready.Address,
                    second.Ready.Key,
                    limit.Token,
                    second.Ready.Fingerprint
                );
                Assert.Contains(await computer.CatalogueAsync(limit.Token), app => app.Name == "run-sample");
            }
            Assert.False(installed!.HasExited);
        }
        finally
        {
            if (installed is not null)
            {
                if (!installed.HasExited)
                    installed.Kill(true);
                await installed.WaitForExitAsync();
                installed.Dispose();
            }
            if (File.Exists(HostProtocol.FingerprintFile(port)))
                File.Delete(HostProtocol.FingerprintFile(port));
            await DeleteWhenReleasedAsync(folder);
        }
    }

    /// <summary>Deletes a folder once the hosts started from it have let go of their files: a host exits a moment after it says so.</summary>
    private static async Task DeleteWhenReleasedAsync(string folder)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(folder, true);
                return;
            }
            catch (UnauthorizedAccessException) when (attempt < 50)
            {
                await Task.Delay(200);
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(200);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_installation_allows_a_temporary_host_that_stops_on_cleanup(bool avalonia)
    {
        string folder = Path.Combine(Path.GetTempPath(), $"unison-temporary-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            Assert.Null(await InstalledLocalHost.TryPrepareAsync(null, [], folder, _ => { }, CancellationToken.None, () => null));
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(30));
            int port;
            await using (
                LocalHost temporary = await LocalHost.StartAsync(
                    Path.GetDirectoryName(avalonia ? HostFixture.AvaloniaHost : HostFixture.HostExecutable)!,
                    [],
                    HostFixture.Key,
                    folder,
                    limit.Token
                )
            )
            {
                await using AutomationSession driver = Session();
                Computer computer = await driver.ConnectAsync(
                    temporary.Ready.Address,
                    temporary.Ready.Key,
                    limit.Token,
                    temporary.Ready.Fingerprint
                );
                port = int.Parse(temporary.Ready.Address.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(Environment.MachineName, computer.Name);
            }
            Assert.False(File.Exists(HostProtocol.FingerprintFile(port)));
            using TcpClient probe = new();
            await Assert.ThrowsAsync<SocketException>(() => probe.ConnectAsync(IPAddress.Loopback, port));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Temporary_host_shutdown_finishes_cleanup_even_with_a_connected_driver()
    {
        using TemporaryFolder work = new();
        string run = Directory.CreateDirectory(Path.Combine(work.Path, new string('r', 115))).FullName;
        string source = Directory.CreateDirectory(Path.Combine(work.Path, "app")).FullName;
        File.WriteAllText(Path.Combine(source, ".unison-app"), "sample.exe");
        File.WriteAllText(Path.Combine(source, "sample.exe"), "");
        string nested = Path.Combine("resources", "localization", "cs", "module");
        Directory.CreateDirectory(Path.Combine(source, nested));
        for (int i = 0; i < 300; i++)
            File.WriteAllText(Path.Combine(source, nested, $"example.{i}.resources.dll"), "fixture");
        string keep = Path.Combine(run, "this-files", "instances", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(keep);
        File.WriteAllText(Path.Combine(keep, "prior.txt"), "keep");
        using CancellationTokenSource limit = new(TimeSpan.FromMinutes(2));
        await using AutomationSession driver = Session();
        string[] copies = new string[4];
        await using (
            LocalHost temporary = await LocalHost.StartAsync(
                Path.GetDirectoryName(HostFixture.HostExecutable)!,
                [new AppDeployment("sample", source, "sample.exe", [])],
                HostFixture.Key,
                run,
                limit.Token
            )
        )
        {
            Computer computer = await driver.ConnectAsync(
                temporary.Ready.Address,
                temporary.Ready.Key,
                limit.Token,
                temporary.Ready.Fingerprint
            );
            for (int i = 0; i < copies.Length; i++)
            {
                copies[i] = await computer.Host!.CreateInstanceAsync("sample", "sample.exe", limit.Token);
                string resource = Path.Combine(copies[i], nested, "example.299.resources.dll");
                Assert.True(resource.Length > 260);
                Assert.Equal("fixture", File.ReadAllText(resource));
            }
            // Simulate an interrupted disconnect that has already removed the marker.
            File.Delete(Path.Combine(copies[1], ".unison-app"));
        }
        Assert.All(copies, path => Assert.False(Directory.Exists(path)));
        Assert.True(File.Exists(Path.Combine(keep, "prior.txt")));
        Assert.True(File.Exists(Path.Combine(source, "sample.exe")));
    }

    [Fact]
    public async Task Broken_installations_and_unrecognized_listeners_are_refused()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"missing-unison-host-{Guid.NewGuid():N}.exe");
        FileNotFoundException failure = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            InstalledLocalHost.TryPrepareAsync(null, [], Path.GetTempPath(), _ => { }, CancellationToken.None, () => missing)
        );
        Assert.Equal(missing, failure.FileName);

        string folder = Path.Combine(Path.GetTempPath(), $"unison-local-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string settings = Path.Combine(folder, "host.json");
        File.WriteAllText(settings, JsonSerializer.Serialize(new { port }));
        using Process current = Process.GetCurrentProcess();
        try
        {
            InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                InstalledLocalHost.PrepareAsync(
                    CopyHost(folder),
                    settings,
                    current.SessionId,
                    null,
                    [],
                    folder,
                    _ => { },
                    CancellationToken.None,
                    _ => throw new InvalidOperationException("The installed host was started despite the occupied port.")
                )
            );
            Assert.Contains("certificate fingerprint is unavailable", refusal.Message);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static async Task AssertReservedAsync(Task change)
    {
        RemoteInvocationException refused = await Assert.ThrowsAsync<RemoteInvocationException>(() => change);
        Assert.Contains("reserved", refused.Message);
    }

    private static AutomationSession Session() => new(new SessionOptions { ObserveOnly = true, Recordings = ScreenRecordings.Never });

    internal static string CopyHost(string folder)
    {
        string host = HostFixture.HostExecutable;
        foreach (string file in Directory.EnumerateFiles(Path.GetDirectoryName(host)!))
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        return Path.Combine(folder, Path.GetFileName(host));
    }

    internal static int FreePort()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static bool HasExited(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }
}
