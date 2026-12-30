using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using StreamJsonRpc;
using Xunit;

namespace Unison.Tests;

/// <summary>A host of its own for a test, started with the settings the test needs, and stopped with it.</summary>
internal sealed class TestHost : IDisposable
{
    private readonly Process _process;

    private TestHost(Process process, int port, string folder)
    {
        _process = process;
        Port = port;
        Folder = folder;
    }

    public int Port { get; }

    public Process Process => _process;

    /// <summary>Its folder for files unless the test gave another.</summary>
    public string Folder { get; }

    /// <summary>Starts a host in a console on a free port with its own folder; the arguments are quoted as Windows reads them.</summary>
    public static async Task<TestHost> StartAsync(string? key, params string[] more)
    {
        TcpListener free = new(IPAddress.Loopback, 0);
        free.Start();
        int port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        string folder = Path.Combine(Path.GetTempPath(), "unison-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        List<string> arguments = ["--console", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        if (key is not null)
            arguments.AddRange(["--key", key]);
        // Its own settings: another running host keeps its own file.
        if (!more.Contains("--settings"))
        {
            string settings = Path.Combine(folder, "host.json");
            File.WriteAllText(settings, "{}");
            arguments.AddRange(["--settings", settings]);
        }
        if (!more.Contains("--files"))
            arguments.AddRange(["--files", Path.Combine(folder, "files")]);
        arguments.AddRange(more);
        Process process = Process.Start(
            new ProcessStartInfo(HostFixture.HostExecutable, Programs.CommandLine(arguments))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        )!;
        TestHost host = new(process, port, folder);
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(30));
        while (!File.Exists(HostProtocol.FingerprintFile(port)))
        {
            if (process.HasExited)
                throw new InvalidOperationException($"The test host exited with code {process.ExitCode}.");
            await Task.Delay(50, limit.Token);
        }
        return host;
    }

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill();
            _process.WaitForExit(10000);
        }
        _process.Dispose();
        try
        {
            if (File.Exists(HostProtocol.FingerprintFile(Port)))
                File.Delete(HostProtocol.FingerprintFile(Port));
            if (Directory.Exists(Folder))
                Directory.Delete(Folder, true);
        }
        catch (IOException)
        {
            // Left in the temporary folder.
        }
    }
}

/// <summary>A connection to a host as the host's handshake sees it, before anything is sent.</summary>
internal sealed class RawConnection : IDisposable
{
    private readonly TcpClient _client;

    private RawConnection(TcpClient client, SslStream stream, string challenge, string fingerprint)
    {
        _client = client;
        Stream = stream;
        Challenge = challenge;
        Fingerprint = fingerprint;
    }

    public SslStream Stream { get; }

    public string Challenge { get; }

    public string Fingerprint { get; }

    public static async Task<RawConnection> OpenAsync(string address, int port)
    {
        TcpClient client = new();
        await client.ConnectAsync(address, port);
        SslStream stream = new(client.GetStream(), false, (_, _, _, _) => true);
        await stream.AuthenticateAsClientAsync("host", null, SslProtocols.Tls12, false);
        string fingerprint = HostProtocol.Fingerprint(stream.RemoteCertificate!.GetRawCertData());
        string[] greeting = (await HostProtocol.ReadLineAsync(stream, CancellationToken.None)).Split(' ');
        return new RawConnection(client, stream, greeting[2], fingerprint);
    }

    public void Dispose()
    {
        Stream.Dispose();
        _client.Dispose();
    }
}

/// <summary>Who a host takes, how long it waits for a driver, and what a driver may change.</summary>
public sealed class HostGuardTests
{
    [Fact]
    [Trait("Speed", "Fast")]
    public void A_starting_host_deletes_the_fingerprints_of_hosts_that_are_gone()
    {
        string folder = Directory.CreateTempSubdirectory("unison-host-fingerprints-").FullName;
        try
        {
            string Old(string name)
            {
                string path = Path.Combine(folder, name);
                File.WriteAllText(path, "fingerprint");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
                return path;
            }
            string listening = Old("host-50001.fingerprint");
            string gone = Old("host-50002.fingerprint");
            string other = Old("host-name.fingerprint");
            string settings = Old("host.json");
            string starting = Path.Combine(folder, "host-50003.fingerprint");
            File.WriteAllText(starting, "fingerprint");

            HostProtocol.RemoveStaleFingerprints(folder, new HashSet<int> { 50001 }, DateTime.UtcNow.AddSeconds(-10));

            Assert.True(File.Exists(listening));
            Assert.False(File.Exists(gone));
            // Written after the ports were read: a host that started meanwhile.
            Assert.True(File.Exists(starting));
            Assert.True(File.Exists(other));
            Assert.True(File.Exists(settings));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    [Trait("Speed", "Fast")]
    public void A_driver_finds_the_key_in_the_settings_of_the_host_of_its_computer()
    {
        string folder = Directory.CreateTempSubdirectory("unison-host-key-").FullName;
        try
        {
            string file = Path.Combine(folder, "host.json");
            File.WriteAllText(file, """{ "port": 5000, "Key": "lab key", "files": "D:\\files" }""");
            Assert.Equal("lab key", HostProtocol.LocalKey(file, 5000, out string? problem));
            Assert.Null(problem);

            // The settings of another host, on another port, are not matched.
            Assert.Null(HostProtocol.LocalKey(file, 5001, out problem));
            Assert.Null(problem);

            // No port written: the usual one.
            File.WriteAllText(file, """{ "key": "usual" }""");
            Assert.Equal("usual", HostProtocol.LocalKey(file, HostProtocol.DefaultPort, out problem));
            Assert.Null(HostProtocol.LocalKey(file, 5000, out problem));

            // No key: none to give. No file: none, and nothing wrong.
            File.WriteAllText(file, """{ "port": 5000 }""");
            Assert.Null(HostProtocol.LocalKey(file, 5000, out problem));
            Assert.Null(problem);
            Assert.Null(HostProtocol.LocalKey(Path.Combine(folder, "none.json"), 5000, out problem));
            Assert.Null(problem);

            // A file that cannot be read says which, so that the refusal can name it.
            File.WriteAllText(file, "{ not json");
            Assert.Null(HostProtocol.LocalKey(file, 5000, out problem));
            Assert.Contains(file, problem);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    [Trait("Speed", "Fast")]
    public void Arguments_are_quoted_as_windows_reads_them_back()
    {
        string[] cases =
        [
            @"C:\Program Files\My App\",
            @"\\server\share\",
            @"say ""hi"" \\",
            @"a\b c\\",
            @"plain",
            @"trailing\\\",
            "",
            @"with ""quote""",
        ];
        foreach (string argument in cases)
        {
            string[] read = ReadBack(Programs.CommandLine(["first", argument, "last"]));
            Assert.Equal(["first", argument, "last"], read);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Host_copies_accesses_and_removes_actor_files_beyond_MAX_PATH(bool longSource)
    {
        using TemporaryFolder work = new();
        string home = Path.Combine(work.Path, new string('h', 112));
        string source = Path.Combine(longSource ? home : work.Path, "prepared apps", "example");
        string relative = Path.Combine("resources", new string('r', 112), "cs", "messages.resources.dll");
        string original = Path.Combine(source, relative);
        if (longSource)
            Assert.True(original.Length > 260);
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        File.WriteAllText(original, "original");
        File.WriteAllText(Path.Combine(source, ".unison-app"), "example.exe");
        string executable = Path.Combine(source, "example.exe");
        File.WriteAllText(executable, "");
        string files = Path.Combine(home, "host files");
        using TestHost host = await TestHost.StartAsync(HostFixture.Key, "--files", files, "--app", $"example={executable}");
        string root;
        await using (AutomationSession session = new(new SessionOptions { Recordings = ScreenRecordings.Never }))
        {
            Computer computer = await session.ConnectAsync($"127.0.0.1:{host.Port}", HostFixture.Key);
            root = await computer.Host!.CreateInstanceAsync("example", "example.exe");
            string copy = Path.Combine(root, relative);
            Assert.True(copy.Length > 260);
            Assert.Equal(copy, Assert.Single(await computer.FilesAsync(Path.GetDirectoryName(copy)!, "*.dll")).Path);
            using MemoryStream data = new();
            await computer.ReadFileAsync(copy, data);
            Assert.Equal("original", Encoding.UTF8.GetString(data.ToArray()));
            await computer.WriteFileAsync(copy.Replace('\\', '/'), new MemoryStream([42]));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(copy));
            Assert.Equal("original", File.ReadAllText(original));
            await Assert.ThrowsAsync<RemoteInvocationException>(() =>
                computer.WriteFileAsync(Path.Combine(new string('x', 120), "..", "..", "escape"), new MemoryStream([1]))
            );
        }
        for (int i = 0; i < 100 && Directory.Exists(root); i++)
            await Task.Delay(50);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task A_host_with_a_key_requires_proof_refuses_bad_relays_and_guards_trailing_separator_files()
    {
        string files =
            Path.Combine(Path.GetTempPath(), "unison-files-" + Guid.NewGuid().ToString("N")) + Path.DirectorySeparatorChar;
        try
        {
            // The argument ends with a backslash: quoted wrongly it would swallow the next one.
            using TestHost host = await TestHost.StartAsync(HostFixture.Key, "--files", files, "--app", $"sample={HostFixture.Sample}");
            await using AutomationSession session = new();

            // Wrong key is refused.
            AutomationFailedException refused = await Assert.ThrowsAsync<AutomationFailedException>(() =>
                session.ConnectAsync($"127.0.0.1:{host.Port}", HostFixture.Key.Substring(0, 3))
            );
            Assert.Contains("not this host's", refused.Message);

            // No proof at all: the host says what to give and where its key is kept.
            using (RawConnection raw = await RawConnection.OpenAsync("127.0.0.1", host.Port))
            {
                await HostProtocol.WriteLineAsync(raw.Stream, "RPC -", CancellationToken.None);
                string answer = await HostProtocol.ReadLineAsync(raw.Stream, CancellationToken.None);
                Assert.StartsWith("NO this host has a key", answer);
                Assert.Contains("UNISON_KEY", answer);
                Assert.Contains("host.json", answer);
            }

            // Relays to non-existent ports are refused.
            foreach (string badPort in new[] { "70000", "0" })
            {
                using RawConnection raw = await RawConnection.OpenAsync("127.0.0.1", host.Port);
                string proof = HostProtocol.Proof(HostFixture.Key, raw.Challenge, raw.Fingerprint);
                await HostProtocol.WriteLineAsync(raw.Stream, $"RELAY {badPort} {proof}", CancellationToken.None);
                string answer = await HostProtocol.ReadLineAsync(raw.Stream, CancellationToken.None);
                Assert.StartsWith("NO ", answer);
            }

            // With the key it connects, exposes the catalogue, reads/writes relative files and blocks path escape.
            Computer computer = await session.ConnectAsync($"127.0.0.1:{host.Port}", HostFixture.Key);
            Assert.Equal(Environment.MachineName, computer.Name);
            Assert.Contains(await computer.CatalogueAsync(), app => app.Name == "sample");
            using (MemoryStream sent = new(Encoding.UTF8.GetBytes("Exercise 1")))
                await computer.WriteFileAsync("inputs/plan.txt", sent);
            using MemoryStream received = new();
            await computer.ReadFileAsync("inputs/plan.txt", received);
            Assert.Equal("Exercise 1", Encoding.UTF8.GetString(received.ToArray()));
            Assert.True(File.Exists(Path.Combine(files, "inputs", "plan.txt")));
            RemoteInvocationException escaped = await Assert.ThrowsAsync<RemoteInvocationException>(() =>
                computer.WriteFileAsync(@"..\outside.txt", new MemoryStream([1]))
            );
            Assert.Contains("escapes", escaped.Message);
        }
        finally
        {
            if (Directory.Exists(files))
                Directory.Delete(files, true);
        }
    }

    [Fact]
    public async Task A_host_without_a_key_accepts_local_drivers_and_console_approval_refuses_other_computers()
    {
        string? address = NetworkInterface
            .GetAllNetworkInterfaces()
            .Where(network =>
                network.OperationalStatus == OperationalStatus.Up && network.NetworkInterfaceType != NetworkInterfaceType.Loopback
            )
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(each => each.Address)
            .FirstOrDefault(each => each.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(each))
            ?.ToString();

        string folder = Directory.CreateTempSubdirectory("unison-approval-").FullName;
        try
        {
            string settings = Path.Combine(folder, "host.json");
            File.WriteAllText(settings, JsonSerializer.Serialize(new { key = HostFixture.Key, requireApproval = true }));

            Task<TestHost> keylessTask = TestHost.StartAsync(key: null);
            Task<TestHost>? approvalTask = address is null ? null : TestHost.StartAsync(key: null, "--settings", settings);

            using TestHost keyless = await keylessTask;
            using TestHost? approval = approvalTask is null ? null : await approvalTask;

            await using AutomationSession session = new();
            Computer local = await session.ConnectAsync($"127.0.0.1:{keyless.Port}");
            Assert.Equal(Environment.MachineName, local.Name);

            if (approval is not null && address is not null)
            {
                AutomationFailedException refused = await Assert.ThrowsAsync<AutomationFailedException>(() =>
                    session.ConnectAsync($"{address}:{approval.Port}", HostFixture.Key)
                );
                Assert.Contains("approve", refused.Message);
                Assert.Contains("--console", refused.Message);
                Assert.Equal(Environment.MachineName, (await session.ConnectAsync($"127.0.0.1:{approval.Port}", HostFixture.Key)).Name);
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [WinDivertFact]
    public async Task The_faults_a_connection_put_on_the_network_are_healed_when_it_ends()
    {
        using TestHost host = await TestHost.StartAsync(HostFixture.Key);
        TcpListener free = new(IPAddress.Loopback, 0);
        free.Start();
        int quiet = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        NetworkFault fault = new("cut-a-quiet-port", Ports: [quiet], Loopback: true, Cut: true, WinDivert: WinDivertFactAttribute.Folder);
        await using AutomationSession watcher = new(new SessionOptions { ObserveOnly = true, Recordings = ScreenRecordings.Never });
        Computer watching = await watcher.ConnectAsync($"127.0.0.1:{host.Port}", HostFixture.Key);
        await using (AutomationSession applying = new(new SessionOptions { ObserveOnly = true, Recordings = ScreenRecordings.Never }))
        {
            Computer computer = await applying.ConnectAsync($"127.0.0.1:{host.Port}", HostFixture.Key);
            await computer.ApplyNetworkFaultAsync(fault);
            Assert.Equal(fault.Name, Assert.Single(await watching.NetworkFaultsAsync()).Name);
        }
        for (int attempt = 0; attempt < 100 && (await watching.NetworkFaultsAsync()).Count > 0; attempt++)
            await Task.Delay(100);
        Assert.Empty(await watching.NetworkFaultsAsync());
    }

    private static string[] ReadBack(string commandLine)
    {
        IntPtr argv = CommandLineToArgvW("program.exe " + commandLine, out int count);
        try
        {
            string[] all = new string[count];
            for (int i = 0; i < count; i++)
                all[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
            return all.Skip(1).ToArray();
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}

/// <summary>Handshake timeout runs in its own collection so its wait overlaps with other tests.</summary>
public sealed class HostHandshakeTimeoutTests
{
    [Fact]
    public async Task A_client_that_sends_nothing_after_tls_is_dropped_within_the_handshake_time()
    {
        using TestHost host = await TestHost.StartAsync(HostFixture.Key);
        using RawConnection silent = await RawConnection.OpenAsync("127.0.0.1", host.Port);
        byte[] one = new byte[1];
        Task<int> read = silent.Stream.ReadAsync(one, 0, 1);
        Task finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.Same(read, finished);
        try
        {
            Assert.Equal(0, await read);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
        {
            // Closed by the host, abruptly.
        }
    }
}

/// <summary>
/// A test that puts a fault on the real network through WinDivert: skipped unless the process runs as administrator and
/// <c>UNISON_TEST_WINDIVERT</c> names a folder with <c>WinDivert.dll</c> and its driver (Clumsy's), so that a run
/// on a computer someone is using does not touch their traffic.
/// </summary>
public sealed class WinDivertFactAttribute : FactAttribute
{
    /// <summary>The variable that names the folder.</summary>
    public const string Variable = "UNISON_TEST_WINDIVERT";

    public WinDivertFactAttribute()
    {
        if (!Elevation.IsElevated)
            Skip = "Faults on the network need administrator rights.";
        else if (!File.Exists(Path.Combine(Folder ?? "", "WinDivert.dll")))
            Skip = $"Faults on the network need WinDivert's folder in {Variable}.";
    }

    /// <summary>The folder with WinDivert's files.</summary>
    public static string? Folder => Environment.GetEnvironmentVariable(Variable);
}

/// <summary>Connections that notice a computer that went away, and calls that give up on one that does not answer.</summary>
public sealed class SilentPeerTests
{
    [Fact]
    [Trait("Speed", "Fast")]
    public async Task Keep_alive_is_on_for_the_connections_of_drivers_and_hosts()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        Assert.Equal(0, (int)client.Client.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        TcpKeepAlive.Enable(client.Client);
        Assert.NotEqual(0, (int)client.Client.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.Equal(20, (int)client.Client.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
        Assert.Equal(4, (int)client.Client.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval)!);
    }

    [Fact]
    public async Task A_silent_host_times_out_and_cancels_connecting()
    {
        // Accepts connections and says nothing, as a hung host would.
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task<TcpClient> firstAccepted = listener.AcceptTcpClientAsync();
        await using AutomationSession timed = new(
            new SessionOptions { ConnectTimeout = TimeSpan.FromSeconds(1), Recordings = ScreenRecordings.Never }
        );
        Stopwatch clock = Stopwatch.StartNew();
        AutomationFailedException failure = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            timed.ConnectAsync($"127.0.0.1:{port}", "key")
        );
        Assert.Equal(ErrorCodes.Timeout, failure.Code);
        Assert.Contains("did not answer within 1 s", failure.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Gave up after {clock.Elapsed}.");
        (await firstAccepted).Dispose();

        await using AutomationSession cancelled = new(new SessionOptions { Recordings = ScreenRecordings.Never });
        using CancellationTokenSource cancel = new(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.ConnectAsync($"127.0.0.1:{port}", "key", cancel.Token));
    }

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr process);

    [Fact]
    public async Task A_session_ends_and_writes_its_report_though_a_host_stopped_answering()
    {
        string results = Directory.CreateTempSubdirectory("unison-silent-").FullName;
        using TestHost host = await TestHost.StartAsync(HostFixture.Key, "--app", $"sample={HostFixture.Sample}");
        int appProcess = 0;
        try
        {
            AutomationSession session = new(
                new SessionOptions
                {
                    ResultsFolder = results,
                    Recordings = ScreenRecordings.Never,
                    PauseWhenControlled = false,
                    ScreenshotSteps = false,
                    TreeSteps = false,
                    CloseTimeout = TimeSpan.FromSeconds(1),
                    TeardownTimeout = TimeSpan.FromSeconds(2),
                }
            );
            Computer computer = await session.ConnectAsync($"127.0.0.1:{host.Port}", HostFixture.Key);
            AutomatedApp app = await computer.LaunchAsync("sample");
            appProcess = app.ProcessId;
            await session.TestAsync("Passes", () => Task.CompletedTask);
            Assert.Equal(0, NtSuspendProcess(host.Process.Handle));
            Stopwatch clock = Stopwatch.StartNew();
            await session.DisposeAsync();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"Ended after {clock.Elapsed}.");
            Assert.True(File.Exists(Path.Combine(session.ResultsFolder, "report.html")));
            Assert.Contains(session.Timeline, entry => entry.Error is not null && entry.Text.Contains(app.Name, StringComparison.Ordinal));
        }
        finally
        {
            if (appProcess > 0)
            {
                try
                {
                    using Process left = Process.GetProcessById(appProcess);
                    left.Kill(true);
                }
                catch (ArgumentException)
                {
                    // Gone already.
                }
            }
            Directory.Delete(results, true);
        }
    }
}

/// <summary>What a session writes: its own folder per session.</summary>
[Trait("Speed", "Fast")]
public sealed class SessionFolderTests
{
    [Fact]
    public async Task Sessions_started_in_the_same_second_get_their_own_folders()
    {
        string root = Directory.CreateTempSubdirectory("unison-sessions-").FullName;
        try
        {
            List<AutomationSession> sessions = [];
            try
            {
                for (int i = 0; i < 6; i++)
                    sessions.Add(new AutomationSession(new SessionOptions { ResultsFolder = root }));
                string[] folders = [.. sessions.Select(session => session.ResultsFolder)];
                Assert.Equal(6, folders.Distinct(StringComparer.OrdinalIgnoreCase).Count());
                Assert.All(folders, folder => Assert.True(Directory.Exists(folder)));
            }
            finally
            {
                foreach (AutomationSession session in sessions)
                    await session.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

/// <summary>Dumps of apps on other computers, and zero-timeout checks.</summary>
[Collection(HostCollection.Name)]
public sealed class SessionDetailsTests(HostFixture host)
{
    [Fact]
    public async Task A_dump_makes_its_folder_failed_dumps_leave_no_file_and_zero_timeout_checks_once()
    {
        await using AutomationSession session = new(new SessionOptions { Recordings = ScreenRecordings.Never, ObserveOnly = true });
        Computer computer = await host.ConnectAsync(session);
        string missing = $"dumps/{Guid.NewGuid():N}/none.dmp";
        Assert.NotNull(await computer.DumpAsync(int.MaxValue - 1, missing));
        Assert.False(File.Exists(Path.Combine(host.Files, missing)));

        await using AutomatedApp app = await computer.LaunchAsync("sample");
        string path = $"dumps/{Guid.NewGuid():N}/sample.dmp";
        Assert.Null(await app.DumpAsync(path));
        Assert.True(new FileInfo(Path.Combine(host.Files, path)).Length > 0);

        Stopwatch clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<AutomationFailedException>(() => app.Ui.ClickAsync("noSuchControl", TimeSpan.Zero));
        await Assert.ThrowsAsync<AutomationFailedException>(() => app.Ui.Expect("noSuchControl").ToShowAsync("x", within: TimeSpan.Zero));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"Two checks took {clock.Elapsed}.");
    }
}
