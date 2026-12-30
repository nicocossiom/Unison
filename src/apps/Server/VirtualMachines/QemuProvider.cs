using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// What QEMU needs the same way whoever starts it: its programs, the accelerator of the system it runs on, and the parts
/// of a Windows machine. Machines use user-mode networking, so nothing needs administrator rights, and every port they
/// offer listens on loopback only.
/// </summary>
internal static class Qemu
{
    /// <summary>A QEMU program: in the folder given, on the path, or where its Windows installer puts it.</summary>
    public static string Program(string? folder, string name)
    {
        string file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        IEnumerable<string> places =
        [
            .. folder is null ? [] : new[] { folder },
            .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries),
            .. OperatingSystem.IsWindows()
                ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qemu") }
                : [],
        ];
        return places.Select(place => Path.Combine(place, file)).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"{file} was not found{(folder is null ? "" : " in " + folder)} or on the path.");
    }

    /// <summary>The hardware accelerator of this system: WHPX on Windows, KVM on Linux, HVF on macOS; plain emulation otherwise.</summary>
    public static string Accelerator() =>
        OperatingSystem.IsWindows() ? "whpx"
        : OperatingSystem.IsLinux() && File.Exists("/dev/kvm") ? "kvm"
        : OperatingSystem.IsMacOS() ? "hvf"
        : "tcg";

    /// <summary>A loopback port nothing listens on now.</summary>
    public static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// A PC with a SATA disk, an Intel network card and a plain display: devices Windows has drivers for, so nothing
    /// needs adding to it. The monitor listens on a loopback port; the screen is shown nowhere. An offline machine cannot
    /// open connections out; forwarded ports still reach it. With virtio, the disk and network card are paravirtual
    /// devices, which need the virtio drivers in Windows but cost the hypervisor far fewer exits than emulated hardware.
    /// </summary>
    public static List<string> Machine(
        int memoryMb,
        int cpus,
        string disk,
        int qmpPort,
        IEnumerable<string> forwards,
        bool offline = false,
        bool virtio = false
    )
    {
        string network =
            (virtio ? "user,model=virtio-net-pci" : "user,model=e1000e")
            + (offline ? ",restrict=on" : "")
            + string.Concat(forwards.Select(forward => ",hostfwd=" + forward));
        return
        [
            "-machine",
            "q35",
            "-accel",
            Accelerator(),
            // What Windows 11 requires (x86-64-v2). "max" passes features WHPX then fails on at boot.
            "-cpu",
            "qemu64,+ssse3,+sse4.1,+sse4.2,+popcnt,+cx16,+lahf-lm",
            "-m",
            memoryMb.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-smp",
            cpus.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-rtc",
            "base=localtime",
            "-nodefaults",
            "-vga",
            "std",
            "-display",
            "none",
            "-device",
            "ahci,id=sata",
            "-drive",
            $"file={Escape(disk)},if=none,id=system,format=qcow2,discard=unmap",
            "-device",
            virtio ? "virtio-blk-pci,drive=system,bootindex=1" : "ide-hd,drive=system,bus=sata.0,bootindex=1",
            "-device",
            "qemu-xhci,id=usb",
            "-device",
            "usb-tablet",
            "-nic",
            network,
            "-qmp",
            $"tcp:127.0.0.1:{qmpPort},server=on,wait=off",
        ];
    }

    /// <summary>A path inside an option list, where commas are doubled.</summary>
    public static string Escape(string path) => path.Replace(",", ",,", StringComparison.Ordinal);

    /// <summary>Runs a QEMU tool to the end; what it printed, or why it failed.</summary>
    public static async Task<string> RunAsync(string program, IEnumerable<string> arguments, CancellationToken cancellation)
    {
        ProcessStartInfo start = new(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellation);
        Task<string> errors = process.StandardError.ReadToEndAsync(cancellation);
        await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException(
                $"{Path.GetFileName(program)} failed ({process.ExitCode}): {(await errors.ConfigureAwait(false)).Trim()}"
            );
        return await output.ConfigureAwait(false);
    }

    /// <summary>Starts a machine, its errors going to a log file; fails at once when QEMU refuses to start.</summary>
    public static async Task<(Process Process, Qmp Monitor)> StartAsync(
        string program,
        IEnumerable<string> arguments,
        string log,
        int qmpPort,
        CancellationToken cancellation
    )
    {
        ProcessStartInfo start = new(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        Process process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        StreamWriter writer = new(log, append: true) { AutoFlush = true };
        process.ErrorDataReceived += (_, e) => Write(e.Data);
        process.OutputDataReceived += (_, e) => Write(e.Data);
        process.Exited += (_, _) =>
        {
            lock (writer)
                writer.Dispose();
        };
        process.EnableRaisingEvents = true;
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        try
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            Task<Qmp> connecting = Qmp.ConnectAsync(qmpPort, TimeSpan.FromSeconds(20), limit.Token);
            Task ended = process.WaitForExitAsync(limit.Token);
            if (await Task.WhenAny(connecting, ended).ConfigureAwait(false) == ended && process.HasExited)
                throw new InvalidOperationException($"QEMU stopped at once: {Tail(log)}");
            return (process, await connecting.ConfigureAwait(false));
        }
        catch
        {
            if (!process.HasExited)
                process.Kill(true);
            process.Dispose();
            throw;
        }

        void Write(string? line)
        {
            if (line is null)
                return;
            lock (writer)
            {
                try
                {
                    writer.WriteLine(line);
                }
                catch (ObjectDisposedException)
                {
                    // QEMU ended.
                }
            }
        }
    }

    /// <summary>The last lines of a log, for an error message.</summary>
    public static string Tail(string log)
    {
        try
        {
            using FileStream file = new(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using StreamReader reader = new(file);
            string[] lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? "it said nothing." : string.Join(" ", lines.TakeLast(3));
        }
        catch (IOException)
        {
            return "its log could not be read.";
        }
    }

    /// <summary>Makes a private key readable by its owner only, as SSH requires.</summary>
    public static void Protect(string keyFile)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return;
        }
        System.Security.AccessControl.FileSecurity security = new();
        security.SetAccessRuleProtection(true, false);
        System.Security.Principal.SecurityIdentifier me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        security.AddAccessRule(
            new System.Security.AccessControl.FileSystemAccessRule(
                me,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow
            )
        );
        new FileInfo(keyFile).SetAccessControl(security);
    }

    /// <summary>Saves the screen of a machine as a PNG.</summary>
    public static Task ScreenshotAsync(Qmp monitor, string path, CancellationToken cancellation) =>
        monitor.ExecuteAsync("screendump", new JsonObject { ["filename"] = Path.GetFullPath(path), ["format"] = "png" }, cancellation);

    /// <summary>Stops a machine: asks QEMU to quit, then ends it if it does not.</summary>
    public static async Task StopAsync(Process process, Qmp? monitor)
    {
        if (!process.HasExited && monitor is not null)
        {
            try
            {
                using CancellationTokenSource limit = new(TimeSpan.FromSeconds(5));
                await monitor.ExecuteAsync("quit", null, limit.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
                when (exception is IOException or OperationCanceledException or InvalidOperationException or SocketException)
            {
                // It is going away, or will be ended below.
            }
        }
        monitor?.Dispose();
        if (!process.WaitForExit(5000))
            process.Kill(true);
        await process.WaitForExitAsync().ConfigureAwait(false);
        process.Dispose();
    }

    /// <summary>Deletes a folder, waiting a little for files QEMU just closed.</summary>
    public static async Task DeleteAsync(string folder)
    {
        for (int attempt = 0; attempt < 10 && Directory.Exists(folder); attempt++)
        {
            try
            {
                Directory.Delete(folder, true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// Starts machines with QEMU, each on a throwaway disk layered over the template's. Where the accelerator can save a
/// running machine (KVM), the first machine of the pool is booted to its desktop and saved once: its disk layer and
/// memory; every machine after that is restored from it, on a layer of its own, in seconds instead of booting.
/// </summary>
public sealed class QemuProvider(VmPoolConfig pool, string workFolder) : IVmProvider
{
    private readonly SemaphoreSlim _saving = new(1, 1);

    /// <summary>A desktop saved once: the disk layer it was saved on and its memory and devices.</summary>
    private sealed record SavedDesktop(string Disk, string Memory);

    /// <inheritdoc/>
    public async Task<IVmLease> StartAsync(string name, int hostPort, CancellationToken cancellation = default)
    {
        string templateFolder = Path.GetFullPath(pool.Template);
        VmTemplate template = VmTemplate.Load(templateFolder);
        SavedDesktop? saved =
            Qemu.Accelerator() == "kvm"
                ? await SavedDesktopAsync(templateFolder, template, hostPort, cancellation).ConfigureAwait(false)
                : null;
        return await StartAsync(
                name,
                hostPort,
                templateFolder,
                template,
                saved?.Disk ?? Path.Combine(templateFolder, template.Disk),
                saved?.Memory,
                cancellation
            )
            .ConfigureAwait(false);
    }

    private async Task<Lease> StartAsync(
        string name,
        int hostPort,
        string templateFolder,
        VmTemplate template,
        string backing,
        string? memory,
        CancellationToken cancellation
    )
    {
        string folder = Path.Combine(Path.GetFullPath(workFolder), "vms", $"{name}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(folder);
        try
        {
            string disk = Path.Combine(folder, "disk.qcow2");
            if (pool.DiskGb is { } wanted)
            {
                // A disk smaller than what it is made from would cut the system's partitions short.
                string info = await Qemu.RunAsync(
                        Qemu.Program(pool.Program, "qemu-img"),
                        ["info", "--output=json", "-U", backing],
                        cancellation
                    )
                    .ConfigureAwait(false);
                long current = System.Text.Json.JsonDocument.Parse(info).RootElement.GetProperty("virtual-size").GetInt64();
                if ((long)wanted * 1024 * 1024 * 1024 < current)
                    throw new ArgumentException($"A disk of {wanted} GB is smaller than the template's {current / 1024 / 1024 / 1024} GB.");
            }
            await Qemu.RunAsync(
                    Qemu.Program(pool.Program, "qemu-img"),
                    [
                        "create",
                        "-q",
                        "-f",
                        "qcow2",
                        "-b",
                        backing,
                        "-F",
                        "qcow2",
                        disk,
                        .. pool.DiskGb is { } size ? [$"{size}G"] : Array.Empty<string>(),
                    ],
                    cancellation
                )
                .ConfigureAwait(false);
            int ssh = Qemu.FreePort();
            int host = Qemu.FreePort();
            int qmp = Qemu.FreePort();
            List<string> arguments = Qemu.Machine(
                pool.MemoryMb,
                pool.Cpus,
                disk,
                qmp,
                [$"tcp:127.0.0.1:{ssh}-:22", $"tcp:127.0.0.1:{host}-:{hostPort}"],
                virtio: template.Virtio
            );
            arguments.AddRange(["-name", name]);
            if (memory is not null)
                arguments.AddRange(["-incoming", "file:" + memory]);
            QemuMachine machine = await QemuMachine
                .StartAsync(
                    Qemu.Program(pool.Program, "qemu-system-x86_64"),
                    arguments,
                    Path.Combine(folder, "qemu.log"),
                    qmp,
                    cancellation
                )
                .ConfigureAwait(false);
            SshEndpoint endpoint = new(
                "127.0.0.1",
                ssh,
                template.User,
                Path.Combine(templateFolder, template.IdentityFile),
                Path.Combine(folder, "known_hosts")
            );
            Lease lease = new(name, endpoint, $"127.0.0.1:{host}", folder, machine, memory is not null);
            if (memory is not null)
            {
                try
                {
                    await machine.ResumeAsync(cancellation).ConfigureAwait(false);
                }
                catch
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            return lease;
        }
        catch
        {
            await Qemu.DeleteAsync(folder).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The pool's saved desktop, made the first time: a machine booted from the template, waited for until its user is
    /// signed in, given a moment to settle and saved. Null when saving it failed; machines then boot.
    /// </summary>
    private async Task<SavedDesktop?> SavedDesktopAsync(
        string templateFolder,
        VmTemplate template,
        int hostPort,
        CancellationToken cancellation
    )
    {
        string templateDisk = Path.Combine(templateFolder, template.Disk);
        string key = $"{File.GetLastWriteTimeUtc(templateDisk).Ticks:x}-{pool.MemoryMb}-{pool.Cpus}";
        string folder = Path.Combine(Path.GetFullPath(workFolder), "saved", $"{pool.Name}-{key}");
        SavedDesktop saved = new(Path.Combine(folder, "disk.qcow2"), Path.Combine(folder, "memory"));
        string done = Path.Combine(folder, "saved");
        await _saving.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (File.Exists(done))
                return saved;
            await Qemu.DeleteAsync(folder).ConfigureAwait(false);
            Directory.CreateDirectory(folder);
            Lease first = await StartAsync($"{pool.Name}-saving", hostPort, templateFolder, template, templateDisk, null, cancellation)
                .ConfigureAwait(false);
            try
            {
                await VmProviders.WaitReadyAsync(first, TimeSpan.FromMinutes(10), null, cancellation).ConfigureAwait(false);
                // Sign-in work goes on for a while after the desktop appears; saving it would repeat it in every machine.
                await Task.Delay(TimeSpan.FromSeconds(20), cancellation).ConfigureAwait(false);
                await first.Machine.SaveStateAsync(saved.Memory, cancellation).ConfigureAwait(false);
                await first.Machine.DisposeAsync().ConfigureAwait(false);
                // The paused machine wrote nothing more to its layer, which now backs every restored machine.
                File.Move(Path.Combine(first.Folder, "disk.qcow2"), saved.Disk);
                await File.WriteAllTextAsync(done, DateTime.UtcNow.ToString("o"), cancellation).ConfigureAwait(false);
                return saved;
            }
            finally
            {
                await first.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException)
        {
            await Qemu.DeleteAsync(folder).ConfigureAwait(false);
            return null;
        }
        finally
        {
            _saving.Release();
        }
    }

    private sealed class Lease(string name, SshEndpoint ssh, string hostAddress, string folder, QemuMachine machine, bool resumed)
        : IVmLease
    {
        public string Name { get; } = name;

        public SshEndpoint Ssh { get; } = ssh;

        public string HostAddress { get; } = hostAddress;

        public bool Resumed { get; } = resumed;

        public QemuMachine Machine => machine;

        public string Folder => folder;

        public Task ScreenshotAsync(string path, CancellationToken cancellation = default) => machine.ScreenshotAsync(path, cancellation);

        public async ValueTask DisposeAsync()
        {
            await machine.DisposeAsync().ConfigureAwait(false);
            await Qemu.DeleteAsync(folder).ConfigureAwait(false);
        }
    }
}
