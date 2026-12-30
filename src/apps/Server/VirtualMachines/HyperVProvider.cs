using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// Starts machines with Hyper-V, through its PowerShell module. Each machine of a pool is a Hyper-V machine of its own
/// (its own network card and address), on a differencing VHDX over the template's, on a switch: Hyper-V's Default
/// Switch unless the pool names another, where the server reaches it at the address Hyper-V reads from it.
/// <para>
/// A machine boots once, waits for its user's desktop, settles and is checkpointed with its memory. Each later lease of
/// it restores that checkpoint and resumes on the desktop in seconds; giving it back turns it off and restores the
/// checkpoint again, throwing away everything it changed. A Hyper-V saved state belongs to one machine, so machines are
/// kept and reset instead of copied. A machine whose checkpoint was taken from another template, size or switch subnet
/// is removed with its disk and made again.
/// </para>
/// <para>
/// The server's user needs Hyper-V turned on and to be in Hyper-V Administrators; nothing else needs administrator
/// rights.
/// </para>
/// </summary>
public sealed class HyperVProvider(VmPoolConfig pool, string workFolder) : IVmProvider
{
    private readonly SemaphoreSlim _checking = new(1, 1);
    private bool _checked;

    /// <summary>What Hyper-V says of a machine before a lease takes it.</summary>
    internal sealed record SlotState(bool Exists, string Notes, bool Checkpoint, string SwitchAddress);

    /// <summary>A slot's state as Hyper-V's script writes it: names in any case.</summary>
    private static readonly System.Text.Json.Serialization.Metadata.JsonTypeInfo<SlotState> SlotStateInfo = ServerJson.Info<SlotState>(
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true, TypeInfoResolver = ServerJson.Default }
    );

    private string SwitchName => string.IsNullOrWhiteSpace(pool.Switch) ? HyperV.DefaultSwitch : pool.Switch;

    /// <inheritdoc/>
    public async Task<IVmLease> StartAsync(string name, int hostPort, CancellationToken cancellation = default)
    {
        await CheckOnceAsync(cancellation).ConfigureAwait(false);
        string templateFolder = Path.GetFullPath(pool.Template);
        VmTemplate template = VmTemplate.Load(templateFolder);
        if (template.HyperVDisk is null)
            throw new InvalidOperationException(
                $"{templateFolder} has no disk for Hyper-V: convert it once with unison vm vhdx --template \"{templateFolder}\"."
            );
        string parent = Path.Combine(templateFolder, template.HyperVDisk);
        if (!File.Exists(parent))
            throw new FileNotFoundException($"The template's Hyper-V disk {parent} is missing.");
        MachineSlot slot = MachineSlot.Claim(Path.Combine(Path.GetFullPath(workFolder), "hyperv"), pool.Name, workFolder);
        try
        {
            SlotState state =
                JsonSerializer.Deserialize(
                    await RunAsync(HyperV.StateScript(slot.Name, SwitchName), cancellation).ConfigureAwait(false),
                    SlotStateInfo
                ) ?? throw new IOException($"Hyper-V said nothing of {slot.Name}.");
            string notes = HyperV.Notes(File.GetLastWriteTimeUtc(parent), pool.MemoryMb, pool.Cpus, SwitchName, state.SwitchAddress);
            bool resume = state.Exists && state.Checkpoint && state.Notes == notes;
            if (resume)
            {
                slot.Saved = true;
                await RunAsync(HyperV.ResumeScript(slot.Name), cancellation).ConfigureAwait(false);
            }
            else
            {
                if (state.Exists)
                    await RunAsync(HyperV.RemoveScript(slot.Name), cancellation).ConfigureAwait(false);
                await Qemu.DeleteAsync(slot.Folder).ConfigureAwait(false);
                Directory.CreateDirectory(slot.Folder);
                await RunAsync(HyperV.CreateScript(slot.Name, slot.Folder, parent, pool.MemoryMb, pool.Cpus, SwitchName), cancellation)
                    .ConfigureAwait(false);
            }
            string address = (
                await RunAsync(HyperV.AddressScript(slot.Name, TimeSpan.FromMinutes(5)), cancellation).ConfigureAwait(false)
            ).Trim();
            string knownHosts = Path.Combine(slot.Folder, "known_hosts");
            File.Delete(knownHosts);
            SshEndpoint endpoint = new(address, 22, template.User, Path.Combine(templateFolder, template.IdentityFile), knownHosts);
            Lease lease = new(this, name, endpoint, $"{address}:{hostPort}", slot, resume);
            if (!resume)
                await CheckpointAsync(lease, slot, notes, cancellation).ConfigureAwait(false);
            return lease;
        }
        catch
        {
            await ReleaseAsync(slot).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Waits for a freshly booted machine's desktop, lets sign-in work settle, and checkpoints it. When the checkpoint
    /// fails, the machine still serves this lease and is removed whole afterwards.
    /// </summary>
    private async Task CheckpointAsync(Lease lease, MachineSlot slot, string notes, CancellationToken cancellation)
    {
        await VmProviders.WaitReadyAsync(lease, TimeSpan.FromMinutes(10), null, cancellation).ConfigureAwait(false);
        // Sign-in work goes on for a while after the desktop appears; checkpointing it would repeat it in every lease.
        await Task.Delay(TimeSpan.FromSeconds(20), cancellation).ConfigureAwait(false);
        try
        {
            await RunAsync(HyperV.CheckpointScript(slot.Name, notes), cancellation).ConfigureAwait(false);
            slot.Saved = true;
        }
        catch (IOException)
        {
            // Without a checkpoint the machine boots again next time.
        }
    }

    /// <summary>
    /// Gives a machine back: resets it to its checkpoint, or, without one or when resetting fails, removes it and
    /// deletes its disk. The claim is let go either way.
    /// </summary>
    private async Task ReleaseAsync(MachineSlot slot)
    {
        using (slot)
        {
            if (slot.Saved)
            {
                try
                {
                    await RunAsync(HyperV.ResetScript(slot.Name), CancellationToken.None).ConfigureAwait(false);
                    return;
                }
                catch (IOException)
                {
                    // Removed below.
                }
            }
            try
            {
                await RunAsync(HyperV.RemoveScript(slot.Name), CancellationToken.None).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Found and removed by the next lease of the slot.
            }
            await Qemu.DeleteAsync(slot.Folder).ConfigureAwait(false);
        }
    }

    /// <summary>Checks once that Hyper-V can be used; until it can, every start says why not.</summary>
    private async Task CheckOnceAsync(CancellationToken cancellation)
    {
        await _checking.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!_checked)
            {
                await HyperV.CheckAsync(pool.Program, cancellation).ConfigureAwait(false);
                _checked = true;
            }
        }
        finally
        {
            _checking.Release();
        }
    }

    private Task<string> RunAsync(string script, CancellationToken cancellation) => HyperV.RunAsync(pool.Program, script, cancellation);

    private sealed class Lease(HyperVProvider provider, string name, SshEndpoint ssh, string hostAddress, MachineSlot slot, bool resumed)
        : IVmLease
    {
        private int _disposed;

        public string Name { get; } = name;

        public SshEndpoint Ssh { get; } = ssh;

        public string HostAddress { get; } = hostAddress;

        public bool Resumed { get; } = resumed;

        public Task ScreenshotAsync(string path, CancellationToken cancellation = default) =>
            provider.RunAsync(HyperV.ScreenshotScript(slot.Name, Path.GetFullPath(path)), cancellation);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await provider.ReleaseAsync(slot).ConfigureAwait(false);
        }
    }
}
