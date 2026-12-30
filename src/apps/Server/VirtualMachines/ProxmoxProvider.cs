using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// Starts machines on Proxmox VE through its REST API, signed in with an API token; nothing reaches the Proxmox host
/// over SSH. The pool's template is imported once as a Proxmox template (<c>unison vm proxmox-import</c>).
/// Each of the pool's machines is a linked clone of it, kept between leases under a name of its own (the pool, a hash
/// of the server's work folder and a number). The server reaches it at the address its QEMU guest agent reports, on
/// the bridge the template's network card joins.
/// <para>
/// A clone boots once, waits for its user's desktop, settles and is snapshotted with its memory. Each later lease rolls
/// it back to that snapshot, which Proxmox resumes on the desktop; giving it back stops it, so the next rollback throws
/// away everything it changed. A clone of another template or size is deleted and cloned again.
/// </para>
/// <para>
/// The token needs, on the template, the clones and the storage: VM.Allocate, VM.Clone, VM.Config.*, VM.PowerMgmt,
/// VM.Snapshot, VM.Snapshot.Rollback, VM.Audit, VM.GuestAgent.Audit (VM.Monitor before Proxmox VE 9), Datastore.AllocateSpace
/// and Datastore.Audit, and SDN.Use on the bridge.
/// </para>
/// </summary>
public sealed class ProxmoxProvider(VmPoolConfig pool, string workFolder) : IVmProvider
{
    private readonly SemaphoreSlim _cloning = new(1, 1);

    private string Node => pool.Node ?? throw new InvalidOperationException($"The Proxmox pool \"{pool.Name}\" names no node.");

    private ProxmoxApi Api() =>
        new(
            pool.Connection
                ?? throw new InvalidOperationException($"The Proxmox pool \"{pool.Name}\" has no connection (its API's address)."),
            pool.Token ?? throw new InvalidOperationException($"The Proxmox pool \"{pool.Name}\" has no API token."),
            Proxmox.Secret(workFolder, pool.Name),
            pool.Fingerprint
        );

    /// <inheritdoc/>
    public async Task<IVmLease> StartAsync(string name, int hostPort, CancellationToken cancellation = default)
    {
        string templateFolder = Path.GetFullPath(pool.Template);
        VmTemplate template = VmTemplate.Load(templateFolder);
        string templateName = Proxmox.TemplateName(templateFolder, template);
        ProxmoxApi api = Api();
        MachineSlot slot = MachineSlot.Claim(Path.Combine(Path.GetFullPath(workFolder), "proxmox"), pool.Name, workFolder);
        int vmid = 0;
        try
        {
            JsonArray machines = await api.MachinesAsync(cancellation).ConfigureAwait(false);
            JsonNode templateVm =
                machines.FirstOrDefault(each => (string?)each?["name"] == templateName && (int?)each?["template"] == 1)
                ?? throw new InvalidOperationException(
                    $"Proxmox has no template {templateName}: import it once with unison vm proxmox-import --template \"{templateFolder}\"."
                );
            // Proxmox keeps a machine's description trimmed, so the notes have no space at either end.
            string notes = string.Create(
                CultureInfo.InvariantCulture,
                $"unison {templateName} {pool.MemoryMb} {pool.Cpus} {pool.DiskGb?.ToString(CultureInfo.InvariantCulture) ?? "template-disk"}"
            );
            string vmName = Proxmox.Name(slot.Name);
            JsonNode? existing = machines.FirstOrDefault(each => (string?)each?["name"] == vmName && (string?)each?["node"] == Node);
            bool resume = false;
            if (existing is not null)
            {
                vmid = (int)existing["vmid"]!;
                JsonNode? config = await api.GetAsync($"nodes/{Node}/qemu/{vmid}/config", cancellation).ConfigureAwait(false);
                JsonArray snapshots =
                    await api.GetAsync($"nodes/{Node}/qemu/{vmid}/snapshot", cancellation).ConfigureAwait(false) as JsonArray ?? [];
                resume =
                    ((string?)config?["description"])?.Trim() == notes
                    && snapshots.Any(each => (string?)each?["name"] == Proxmox.Snapshot && each?["vmstate"] is not null);
                if (!resume)
                {
                    await RemoveAsync(api, vmid, cancellation).ConfigureAwait(false);
                    vmid = 0;
                }
            }
            if (resume)
            {
                slot.Saved = true;
                await StopAsync(api, vmid, cancellation).ConfigureAwait(false);
                await api.WaitAsync(
                        Node,
                        await api.PostAsync(
                                $"nodes/{Node}/qemu/{vmid}/snapshot/{Proxmox.Snapshot}/rollback",
                                [new("start", "1")],
                                cancellation
                            )
                            .ConfigureAwait(false),
                        TimeSpan.FromMinutes(10),
                        cancellation
                    )
                    .ConfigureAwait(false);
            }
            else
                vmid = await CloneAsync(api, (int)templateVm["vmid"]!, vmName, notes, template.Virtio, cancellation).ConfigureAwait(false);
            string address = await AddressAsync(api, vmid, TimeSpan.FromMinutes(5), cancellation).ConfigureAwait(false);
            string knownHosts = Path.Combine(slot.Folder, "known_hosts");
            Directory.CreateDirectory(slot.Folder);
            File.Delete(knownHosts);
            SshEndpoint endpoint = new(address, 22, template.User, Path.Combine(templateFolder, template.IdentityFile), knownHosts);
            Lease lease = new(this, api, name, endpoint, $"{address}:{hostPort}", slot, vmid, resume);
            if (!resume)
                await SnapshotAsync(lease, api, vmid, slot, cancellation).ConfigureAwait(false);
            return lease;
        }
        catch
        {
            await ReleaseAsync(api, slot, vmid).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A linked clone of the template, sized as the pool says and started.</summary>
    private async Task<int> CloneAsync(ProxmoxApi api, int template, string name, string notes, bool virtio, CancellationToken cancellation)
    {
        int vmid;
        // Two clones asking at once would be given the same free number.
        await _cloning.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            vmid = await api.NextIdAsync(cancellation).ConfigureAwait(false);
            await api.WaitAsync(
                    Node,
                    await api.PostAsync(
                            $"nodes/{Node}/qemu/{template}/clone",
                            [new("newid", vmid.ToString(CultureInfo.InvariantCulture)), new("name", name), new("full", "0")],
                            cancellation
                        )
                        .ConfigureAwait(false),
                    TimeSpan.FromMinutes(10),
                    cancellation
                )
                .ConfigureAwait(false);
        }
        finally
        {
            _cloning.Release();
        }
        await api.PutAsync(
                $"nodes/{Node}/qemu/{vmid}/config",
                [
                    new("description", notes),
                    new("memory", pool.MemoryMb.ToString(CultureInfo.InvariantCulture)),
                    new("cores", pool.Cpus.ToString(CultureInfo.InvariantCulture)),
                ],
                cancellation
            )
            .ConfigureAwait(false);
        if (pool.DiskGb is { } size)
            await api.WaitAsync(
                    Node,
                    await api.PutAsync(
                            $"nodes/{Node}/qemu/{vmid}/resize",
                            [new("disk", virtio ? "virtio0" : "sata0"), new("size", $"{size}G")],
                            cancellation
                        )
                        .ConfigureAwait(false),
                    TimeSpan.FromMinutes(5),
                    cancellation
                )
                .ConfigureAwait(false);
        await api.WaitAsync(
                Node,
                await api.PostAsync($"nodes/{Node}/qemu/{vmid}/status/start", null, cancellation).ConfigureAwait(false),
                TimeSpan.FromMinutes(5),
                cancellation
            )
            .ConfigureAwait(false);
        return vmid;
    }

    /// <summary>
    /// Waits for a freshly booted clone's desktop, lets sign-in work settle, and snapshots it with its memory. When the
    /// snapshot fails, the clone still serves this lease and is deleted afterwards.
    /// </summary>
    private async Task SnapshotAsync(Lease lease, ProxmoxApi api, int vmid, MachineSlot slot, CancellationToken cancellation)
    {
        await VmProviders.WaitReadyAsync(lease, TimeSpan.FromMinutes(10), null, cancellation).ConfigureAwait(false);
        // Sign-in work goes on for a while after the desktop appears; snapshotting it would repeat it in every lease.
        await Task.Delay(TimeSpan.FromSeconds(20), cancellation).ConfigureAwait(false);
        try
        {
            await api.WaitAsync(
                    Node,
                    await api.PostAsync(
                            $"nodes/{Node}/qemu/{vmid}/snapshot",
                            [new("snapname", Proxmox.Snapshot), new("vmstate", "1"), new("description", "Signed-in desktop")],
                            cancellation
                        )
                        .ConfigureAwait(false),
                    TimeSpan.FromMinutes(10),
                    cancellation
                )
                .ConfigureAwait(false);
            slot.Saved = true;
        }
        catch (IOException)
        {
            // Without a snapshot the clone is deleted and cloned again next time.
        }
    }

    /// <summary>
    /// The IPv4 address the machine's guest agent reports, once it reports one: not loopback and not link-local, which
    /// Windows gives itself before DHCP answers.
    /// </summary>
    private async Task<string> AddressAsync(ProxmoxApi api, int vmid, TimeSpan limit, CancellationToken cancellation)
    {
        DateTime until = DateTime.UtcNow + limit;
        string why = "its guest agent did not answer";
        while (DateTime.UtcNow < until)
        {
            try
            {
                JsonNode? answer = await api.GetAsync($"nodes/{Node}/qemu/{vmid}/agent/network-get-interfaces", cancellation)
                    .ConfigureAwait(false);
                IEnumerable<string> addresses = (answer?["result"] as JsonArray ?? [])
                    .SelectMany(card => card?["ip-addresses"] as JsonArray ?? [])
                    .Where(each => (string?)each?["ip-address-type"] == "ipv4")
                    .Select(each => (string?)each?["ip-address"] ?? "")
                    .Where(each =>
                        each.Length > 0
                        && !each.StartsWith("127.", StringComparison.Ordinal)
                        && !each.StartsWith("169.254.", StringComparison.Ordinal)
                    );
                if (addresses.FirstOrDefault() is { } address)
                    return address;
                why = "it has no IPv4 address yet";
            }
            catch (IOException exception)
            {
                why = exception.Message;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellation).ConfigureAwait(false);
        }
        throw new TimeoutException($"Proxmox reported no address of machine {vmid} in {limit.TotalMinutes:0} minutes: {why}.");
    }

    /// <summary>Stops a machine at once, if it runs.</summary>
    private async Task StopAsync(ProxmoxApi api, int vmid, CancellationToken cancellation)
    {
        JsonNode? status = await api.GetAsync($"nodes/{Node}/qemu/{vmid}/status/current", cancellation).ConfigureAwait(false);
        if ((string?)status?["status"] == "stopped")
            return;
        await api.WaitAsync(
                Node,
                await api.PostAsync($"nodes/{Node}/qemu/{vmid}/status/stop", [new("skiplock", "0")], cancellation).ConfigureAwait(false),
                TimeSpan.FromMinutes(5),
                cancellation
            )
            .ConfigureAwait(false);
    }

    /// <summary>Stops and deletes a machine with its disks.</summary>
    private async Task RemoveAsync(ProxmoxApi api, int vmid, CancellationToken cancellation)
    {
        await StopAsync(api, vmid, cancellation).ConfigureAwait(false);
        await api.WaitAsync(
                Node,
                await api.DeleteAsync($"nodes/{Node}/qemu/{vmid}?purge=1&destroy-unreferenced-disks=1", cancellation).ConfigureAwait(false),
                TimeSpan.FromMinutes(5),
                cancellation
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Gives a machine back: stops it when it has its snapshot, for the next lease to roll back, or else deletes it. The
    /// claim is let go either way.
    /// </summary>
    private async Task ReleaseAsync(ProxmoxApi api, MachineSlot slot, int vmid)
    {
        using (api)
        using (slot)
        {
            if (vmid == 0)
                return;
            try
            {
                if (slot.Saved)
                    await StopAsync(api, vmid, CancellationToken.None).ConfigureAwait(false);
                else
                    await RemoveAsync(api, vmid, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or TimeoutException)
            {
                // The next lease of the slot finds it and stops or deletes it.
            }
        }
    }

    private sealed class Lease(
        ProxmoxProvider provider,
        ProxmoxApi api,
        string name,
        SshEndpoint ssh,
        string hostAddress,
        MachineSlot slot,
        int vmid,
        bool resumed
    ) : IVmLease
    {
        private int _disposed;

        public string Name { get; } = name;

        public SshEndpoint Ssh { get; } = ssh;

        public string HostAddress { get; } = hostAddress;

        public bool Resumed { get; } = resumed;

        public Task ScreenshotAsync(string path, CancellationToken cancellation = default) =>
            throw new InvalidOperationException(
                $"Proxmox's API takes no screenshots; machine {vmid} shows its screen in Proxmox's console."
            );

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await provider.ReleaseAsync(api, slot, vmid).ConfigureAwait(false);
        }
    }
}
