using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// Starts machines as libvirt domains, through <c>virsh</c> on the server's computer, so they show in virt-manager and
/// Cockpit like any other. Each machine runs on a throwaway qcow2 layer over the template's disk, with the same devices
/// as the QEMU provider's, and user-mode networking through passt: its SSH and host ports are forwarded from loopback
/// ports of the server's computer. That keeps every machine on a network of its own with the same address, which a
/// restored desktop needs, where a shared libvirt network would give restored copies one address between them.
/// <para>
/// Each of a pool's machines is a domain of its own name (the pool, a hash of the server's work folder and a number).
/// It boots once, waits for its user's desktop, settles and is saved by libvirt (<c>virsh save</c>): its memory, and
/// its disk layer kept beneath every later lease's. Each later lease restores it in seconds on a fresh layer; giving
/// it back destroys the domain and its layer. libvirt restores a saved domain only under its own name and identity,
/// so one saved desktop serves one machine at a time, and each machine keeps its own. A machine saved from another
/// template or size is booted and saved again.
/// </para>
/// <para>
/// With the system connection (the default), libvirt's QEMU user must be able to read the template and the server's
/// work folder; libvirt gives each disk it opens to that user. Where saving fails, machines boot every time.
/// </para>
/// </summary>
public sealed class LibvirtProvider(VmPoolConfig pool, string workFolder) : IVmProvider
{
    private string Connection => string.IsNullOrWhiteSpace(pool.Connection) ? Libvirt.DefaultConnection : pool.Connection;

    /// <inheritdoc/>
    public async Task<IVmLease> StartAsync(string name, int hostPort, CancellationToken cancellation = default)
    {
        string templateFolder = Path.GetFullPath(pool.Template);
        VmTemplate template = VmTemplate.Load(templateFolder);
        string templateDisk = Path.Combine(templateFolder, template.Disk);
        MachineSlot slot = MachineSlot.Claim(Path.Combine(Path.GetFullPath(workFolder), "libvirt"), pool.Name, workFolder);
        try
        {
            string saved = Path.Combine(slot.Folder, "saved");
            string notes = string.Create(
                CultureInfo.InvariantCulture,
                $"{File.GetLastWriteTimeUtc(templateDisk).Ticks:x} {pool.MemoryMb} {pool.Cpus} {pool.DiskGb} {template.Virtio}"
            );
            string notesFile = Path.Combine(saved, "notes");
            // A domain left behind by a server that stopped without giving it back.
            await DestroyAsync(slot.Name).ConfigureAwait(false);
            slot.Saved = File.Exists(notesFile) && await File.ReadAllTextAsync(notesFile, cancellation).ConfigureAwait(false) == notes;
            if (!slot.Saved)
            {
                await Qemu.DeleteAsync(slot.Folder).ConfigureAwait(false);
                Directory.CreateDirectory(slot.Folder);
                Lease? booted = await BootAndSaveAsync(name, hostPort, slot, template, templateFolder, templateDisk, notes, cancellation)
                    .ConfigureAwait(false);
                if (booted is not null)
                    return booted;
            }
            return await RestoreAsync(name, hostPort, slot, template, templateFolder, cancellation).ConfigureAwait(false);
        }
        catch
        {
            await ReleaseAsync(slot).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Boots the machine from the template, waits for its desktop, lets sign-in work settle and saves it. Null once it is
    /// saved, for the lease to restore it; the booted machine itself when saving failed, so that it serves the lease.
    /// </summary>
    private async Task<Lease?> BootAndSaveAsync(
        string name,
        int hostPort,
        MachineSlot slot,
        VmTemplate template,
        string templateFolder,
        string templateDisk,
        string notes,
        CancellationToken cancellation
    )
    {
        string disk = Path.Combine(slot.Folder, "boot.qcow2");
        await LayerAsync(templateDisk, disk, pool.DiskGb, cancellation).ConfigureAwait(false);
        int ssh = Qemu.FreePort();
        int host = Qemu.FreePort();
        XDocument domain = Libvirt.Domain(slot.Name, pool.MemoryMb, pool.Cpus, disk, template.Virtio, [(ssh, 22), (host, hostPort)]);
        string description = Path.Combine(slot.Folder, "domain.xml");
        domain.Save(description);
        await VirshAsync(["create", description], cancellation).ConfigureAwait(false);
        Lease lease = new(this, name, Endpoint(ssh, slot, template, templateFolder), $"127.0.0.1:{host}", slot, false);
        await VmProviders.WaitReadyAsync(lease, TimeSpan.FromMinutes(10), null, cancellation).ConfigureAwait(false);
        // Sign-in work goes on for a while after the desktop appears; saving it would repeat it in every lease.
        await Task.Delay(TimeSpan.FromSeconds(20), cancellation).ConfigureAwait(false);
        string saved = Path.Combine(slot.Folder, "saved");
        Directory.CreateDirectory(saved);
        try
        {
            await VirshAsync(["save", slot.Name, Path.Combine(saved, "memory")], cancellation).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Without a saved desktop the booted machine serves this lease and is thrown away afterwards.
            return lease;
        }
        string described = await VirshAsync(["save-image-dumpxml", Path.Combine(saved, "memory")], cancellation).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(saved, "domain.xml"), described, cancellation).ConfigureAwait(false);
        // The saved domain wrote nothing more to its layer, which now lies beneath every lease's.
        File.Move(disk, Path.Combine(saved, "disk.qcow2"));
        await File.WriteAllTextAsync(Path.Combine(saved, "notes"), notes, cancellation).ConfigureAwait(false);
        slot.Saved = true;
        return null;
    }

    /// <summary>Restores the machine's saved desktop on a fresh layer, with ports of its own.</summary>
    private async Task<Lease> RestoreAsync(
        string name,
        int hostPort,
        MachineSlot slot,
        VmTemplate template,
        string templateFolder,
        CancellationToken cancellation
    )
    {
        string saved = Path.Combine(slot.Folder, "saved");
        string disk = Path.Combine(slot.Folder, "lease.qcow2");
        File.Delete(disk);
        await LayerAsync(Path.Combine(saved, "disk.qcow2"), disk, null, cancellation).ConfigureAwait(false);
        int ssh = Qemu.FreePort();
        int host = Qemu.FreePort();
        XDocument domain = Libvirt.Restored(XDocument.Load(Path.Combine(saved, "domain.xml")), disk, [(ssh, 22), (host, hostPort)]);
        string description = Path.Combine(slot.Folder, "lease.xml");
        domain.Save(description);
        await VirshAsync(["restore", Path.Combine(saved, "memory"), "--xml", description], cancellation).ConfigureAwait(false);
        return new Lease(this, name, Endpoint(ssh, slot, template, templateFolder), $"127.0.0.1:{host}", slot, true);
    }

    private static SshEndpoint Endpoint(int port, MachineSlot slot, VmTemplate template, string templateFolder)
    {
        string knownHosts = Path.Combine(slot.Folder, "known_hosts");
        File.Delete(knownHosts);
        return new SshEndpoint("127.0.0.1", port, template.User, Path.Combine(templateFolder, template.IdentityFile), knownHosts);
    }

    /// <summary>A qcow2 layer over a disk, grown to a size when one is given.</summary>
    private Task<string> LayerAsync(string backing, string disk, int? sizeGb, CancellationToken cancellation) =>
        Qemu.RunAsync(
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
                .. sizeGb is { } size ? [$"{size}G"] : Array.Empty<string>(),
            ],
            cancellation
        );

    /// <summary>Stops a domain at once, if it runs; its layer is thrown away after.</summary>
    private async Task DestroyAsync(string domain)
    {
        try
        {
            await VirshAsync(["destroy", domain], CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // It was not running.
        }
    }

    /// <summary>Gives a machine back: destroys its domain and its lease's layer, and all of it when it has no saved desktop.</summary>
    private async Task ReleaseAsync(MachineSlot slot)
    {
        using (slot)
        {
            await DestroyAsync(slot.Name).ConfigureAwait(false);
            if (slot.Saved)
            {
                foreach (string file in new[] { "lease.qcow2", "lease.xml", "known_hosts", "screen" })
                    File.Delete(Path.Combine(slot.Folder, file));
            }
            else
                await Qemu.DeleteAsync(slot.Folder).ConfigureAwait(false);
        }
    }

    private Task<string> VirshAsync(string[] arguments, CancellationToken cancellation) =>
        Libvirt.RunAsync(pool.Program, Connection, arguments, cancellation);

    private sealed class Lease(LibvirtProvider provider, string name, SshEndpoint ssh, string hostAddress, MachineSlot slot, bool resumed)
        : IVmLease
    {
        private int _disposed;

        public string Name { get; } = name;

        public SshEndpoint Ssh { get; } = ssh;

        public string HostAddress { get; } = hostAddress;

        public bool Resumed { get; } = resumed;

        public async Task ScreenshotAsync(string path, CancellationToken cancellation = default)
        {
            string screen = Path.Combine(slot.Folder, "screen");
            await provider.VirshAsync(["screenshot", slot.Name, screen], cancellation).ConfigureAwait(false);
            Libvirt.ScreenshotToPng(screen, Path.GetFullPath(path));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await provider.ReleaseAsync(slot).ConfigureAwait(false);
        }
    }
}
