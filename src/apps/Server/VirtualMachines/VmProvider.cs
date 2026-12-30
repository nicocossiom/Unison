using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Protocol;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// Virtual machines a server may start for runs, all from one template. In an environment, <c>vm:</c> and the pool's
/// name stands for one machine of it.
/// </summary>
/// <param name="Name">How environments name it.</param>
/// <param name="Template">The folder a template was built into.</param>
/// <param name="Provider">What runs the machines: <c>qemu</c>, <c>hyperv</c>, <c>libvirt</c> or <c>proxmox</c>.</param>
/// <param name="MemoryMb">Memory of each machine.</param>
/// <param name="Cpus">Processors of each machine.</param>
/// <param name="Max">How many of its machines may run at once.</param>
/// <param name="Program">The folder of the provider's programs, when they are not on the path.</param>
/// <param name="RunsOnly">Only runs may use it; people cannot get its machines by hand.</param>
/// <param name="DiskGb">The size of each machine's disk; the template's own when null. A larger one is grown.</param>
/// <param name="Switch">Hyper-V: the virtual switch its machines join; Hyper-V's Default Switch when empty.</param>
/// <param name="Connection">
/// libvirt: the connection URI, <see cref="Libvirt.DefaultConnection"/> when empty. Proxmox: the address of its API,
/// such as <c>https://pve.example:8006</c>.
/// </param>
/// <param name="Node">Proxmox: the node its machines run on, where the template was imported.</param>
/// <param name="Token">
/// Proxmox: the API token signed in with (<c>user@realm!name</c>); its secret is kept apart, see
/// <see cref="Proxmox.Secret"/>.
/// </param>
/// <param name="Fingerprint">
/// Proxmox: the SHA-256 fingerprint of its API's certificate, trusted instead of an authority; an authority the
/// server's computer trusts when empty.
/// </param>
public sealed record VmPoolConfig(
    string Name,
    string Template,
    string Provider = "qemu",
    int MemoryMb = 4096,
    int Cpus = 2,
    int Max = 2,
    string? Program = null,
    bool RunsOnly = false,
    int? DiskGb = null,
    string? Switch = null,
    string? Connection = null,
    string? Node = null,
    string? Token = null,
    string? Fingerprint = null
);

/// <summary>How to reach a computer over SSH when its name alone does not say it; what is null comes from the SSH configuration.</summary>
/// <param name="Address">Its address.</param>
/// <param name="Port">Its SSH port.</param>
/// <param name="User">The user to sign in as.</param>
/// <param name="IdentityFile">The private key to sign in with, the only one tried.</param>
/// <param name="KnownHostsFile">Where its host key is remembered.</param>
public sealed record SshEndpoint(string Address, int? Port, string? User, string? IdentityFile, string? KnownHostsFile);

/// <summary>What a template folder holds besides its disk: <c>vm.json</c>.</summary>
/// <param name="Disk">The disk, relative to the folder.</param>
/// <param name="User">The user signed in on the desktop, who SSH signs in as.</param>
/// <param name="IdentityFile">The private key its SSH server accepts, relative to the folder.</param>
/// <param name="Os">What was installed.</param>
/// <param name="Virtio">Its disk and network card are virtio devices, whose drivers it has, instead of emulated SATA and Intel ones.</param>
/// <param name="HyperVDisk">The same disk converted to VHDX for Hyper-V, relative to the folder; none until it is converted.</param>
/// <param name="ProxmoxDisk">
/// The same disk with the QEMU guest agent and its driver installed, for Proxmox, relative to the folder; none until it
/// is prepared.
/// </param>
public sealed record VmTemplate(
    string Disk,
    string User,
    string IdentityFile,
    string Os,
    bool Virtio = false,
    string? HyperVDisk = null,
    string? ProxmoxDisk = null
)
{
    /// <summary>The name of the file in a template folder.</summary>
    public const string FileName = "vm.json";

    /// <summary>Reads a template folder.</summary>
    public static VmTemplate Load(string folder)
    {
        string file = Path.Combine(folder, FileName);
        if (!File.Exists(file))
            throw new FileNotFoundException($"{folder} is not a virtual machine template: it has no {FileName}.");
        return JsonSerializer.Deserialize(File.ReadAllText(file), ServerJson.Default.VmTemplate)
            ?? throw new InvalidDataException($"{file} is empty.");
    }
}

/// <summary>A machine started for a run. Disposing it stops it and throws away everything it changed.</summary>
public interface IVmLease : IAsyncDisposable
{
    /// <summary>Its name in the run.</summary>
    string Name { get; }

    /// <summary>How to reach it over SSH.</summary>
    SshEndpoint Ssh { get; }

    /// <summary>The address its host is reached at, port included.</summary>
    string HostAddress { get; }

    /// <summary>Saves what its screen shows as a PNG, for when it never becomes reachable.</summary>
    Task ScreenshotAsync(string path, CancellationToken cancellation = default);

    /// <summary>It was restored from a saved desktop instead of started, so its clock shows when that was saved.</summary>
    bool Resumed => false;
}

/// <summary>Something that starts machines from a template: a hypervisor, local or remote.</summary>
public interface IVmProvider
{
    /// <summary>Starts a machine from the pool's template, on a disk of its own that is thrown away afterwards.</summary>
    /// <param name="name">Its name in the run.</param>
    /// <param name="hostPort">The port its host listens on inside it.</param>
    /// <param name="cancellation">Stops waiting.</param>
    Task<IVmLease> StartAsync(string name, int hostPort, CancellationToken cancellation = default);
}

/// <summary>Makes the provider a pool names.</summary>
public static class VmProviders
{
    /// <summary>
    /// How to set up a machine over SSH, waiting until its user's desktop is there. When it never is, a picture of its
    /// screen is saved beside the error, if a folder is given. Every minute, <paramref name="progress"/> is told why it is
    /// not ready yet.
    /// </summary>
    public static async Task<ComputerSetup> WaitReadyAsync(
        IVmLease lease,
        TimeSpan limit,
        string? evidence = null,
        CancellationToken cancellation = default,
        Func<string, Task>? progress = null
    )
    {
        ComputerSetup setup = new(lease.Name) { Endpoint = lease.Ssh, HostAddress = lease.HostAddress };
        DateTime started = DateTime.UtcNow;
        DateTime until = started + limit;
        DateTime nextReport = started.AddMinutes(1);
        string why = "it did not answer";
        while (DateTime.UtcNow < until)
        {
            if (progress is not null && DateTime.UtcNow >= nextReport)
            {
                nextReport = DateTime.UtcNow.AddMinutes(1);
                await progress($"not ready after {(DateTime.UtcNow - started).TotalMinutes:0} min: {why}").ConfigureAwait(false);
            }
            try
            {
                ComputerCheck check = await setup.CheckAsync(cancellation).ConfigureAwait(false);
                if (check.SignedIn && !check.Locked)
                {
                    if (lease.Resumed)
                        await setup
                            .RunAsync($"Set-Date -Date ([DateTime]::Parse('{DateTime.UtcNow:o}')) | Out-Null", cancellation)
                            .ConfigureAwait(false);
                    return setup;
                }
                why = check.SignedIn ? "its desktop is locked" : $"{check.User} is not signed in";
            }
            catch (IOException exception)
            {
                why = exception.Message;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellation).ConfigureAwait(false);
        }
        if (evidence is not null)
        {
            try
            {
                Directory.CreateDirectory(evidence);
                await lease.ScreenshotAsync(Path.Combine(evidence, lease.Name + "-not-ready.png"), cancellation).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                // The error below still says why.
            }
        }
        throw new TimeoutException($"{lease.Name} was not ready in {limit.TotalMinutes:0} minutes: {why}.");
    }

    /// <summary>
    /// Why a pool cannot start machines on this computer, as far as can be told without starting one, or null: its
    /// template, its provider's programs (QEMU) or Hyper-V and its disk. libvirt and Proxmox are only reached when a
    /// machine starts.
    /// </summary>
    public static async Task<string?> ProblemAsync(VmPoolConfig pool, CancellationToken cancellation = default)
    {
        string folder = Path.GetFullPath(pool.Template);
        VmTemplate template;
        try
        {
            template = VmTemplate.Load(folder);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return exception.Message;
        }
        try
        {
            switch (pool.Provider.ToLowerInvariant())
            {
                case "qemu":
                    Qemu.Program(pool.Program, "qemu-system-x86_64");
                    Qemu.Program(pool.Program, "qemu-img");
                    return File.Exists(Path.Combine(folder, template.Disk)) ? null : $"The template's disk {template.Disk} is missing.";
                case "hyperv":
                    await HyperV.CheckAsync(pool.Program, cancellation).ConfigureAwait(false);
                    return template.HyperVDisk is null
                            ? $"The template has no disk for Hyper-V: convert it once with unison vm vhdx --template \"{folder}\"."
                        : File.Exists(Path.Combine(folder, template.HyperVDisk)) ? null
                        : $"The template's Hyper-V disk {template.HyperVDisk} is missing.";
                case "libvirt" or "proxmox":
                    return null;
                default:
                    return $"No virtual machine provider \"{pool.Provider}\"; there are: qemu, hyperv, libvirt, proxmox.";
            }
        }
        catch (Exception exception)
            when (exception
                    is IOException
                        or InvalidOperationException
                        or PlatformNotSupportedException
                        or System.ComponentModel.Win32Exception
            )
        {
            return exception.Message;
        }
    }

    /// <summary>The provider of a pool; work files go under the folder given.</summary>
    public static IVmProvider Create(VmPoolConfig pool, string workFolder) =>
        pool.Provider.ToLowerInvariant() switch
        {
            "qemu" => new QemuProvider(pool, workFolder),
            "hyperv" => new HyperVProvider(pool, workFolder),
            "libvirt" => new LibvirtProvider(pool, workFolder),
            "proxmox" => new ProxmoxProvider(pool, workFolder),
            _ => throw new ArgumentException(
                $"No virtual machine provider \"{pool.Provider}\"; there are: qemu, hyperv, libvirt, proxmox."
            ),
        };
}
