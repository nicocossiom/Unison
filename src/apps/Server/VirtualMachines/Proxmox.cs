using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// What a Proxmox pool needs besides its machines: the token's secret, the names its templates and machines have in
/// Proxmox, and importing a template once as a Proxmox template.
/// </summary>
public static class Proxmox
{
    /// <summary>The environment variable that holds a Proxmox API token's secret, for every pool that has no stored one.</summary>
    public const string SecretVariable = "UNISON_PROXMOX_SECRET";

    /// <summary>The snapshot each machine is rolled back to: its user's desktop, signed in, with its memory.</summary>
    public const string Snapshot = "desktop";

    /// <summary>
    /// The secret of a pool's API token: stored in the server's folder by <see cref="StoreSecret"/> (on Windows encrypted
    /// for the server's user, elsewhere in a file only that user may read, as the server keeps its certificate), or else
    /// from <see cref="SecretVariable"/>. Never in <c>server.json</c>.
    /// </summary>
    public static string Secret(string serverFolder, string pool)
    {
        string file = SecretFile(serverFolder, pool);
        if (File.Exists(file))
        {
            byte[] stored = File.ReadAllBytes(file);
            return Encoding.UTF8.GetString(
                OperatingSystem.IsWindows() ? ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser) : stored
            );
        }
        return Environment.GetEnvironmentVariable(SecretVariable) is { Length: > 0 } secret
            ? secret
            : throw new InvalidOperationException(
                $"The pool \"{pool}\" has no Proxmox token secret: store it with unison vm proxmox-secret, or set {SecretVariable}."
            );
    }

    /// <summary>Stores the secret of a pool's API token in the server's folder, where <see cref="Secret"/> reads it.</summary>
    public static void StoreSecret(string serverFolder, string pool, string secret)
    {
        string file = SecretFile(serverFolder, pool);
        Directory.CreateDirectory(serverFolder);
        byte[] plain = Encoding.UTF8.GetBytes(secret.Trim());
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(file, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
            return;
        }
        File.WriteAllBytes(file, []);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllBytes(file, plain);
    }

    private static string SecretFile(string serverFolder, string pool) =>
        Path.Combine(Path.GetFullPath(serverFolder), $"proxmox-{Name(pool)}.secret" + (OperatingSystem.IsWindows() ? ".protected" : ""));

    /// <summary>A name as Proxmox accepts one for a machine: letters, digits and hyphens, in lower case.</summary>
    public static string Name(string text)
    {
        StringBuilder name = new();
        foreach (char each in text.ToLowerInvariant())
            name.Append(char.IsAsciiLetterOrDigit(each) ? each : '-');
        return name.ToString().Trim('-');
    }

    /// <summary>
    /// The name of a template once imported to Proxmox: its folder's name and when its disk for Proxmox was written, so
    /// that a template built or prepared again is imported again instead of mistaken for the old one.
    /// </summary>
    public static string TemplateName(string templateFolder, VmTemplate template) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"unison-{Name(Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(templateFolder))))}-{File.GetLastWriteTimeUtc(Path.Combine(templateFolder, template.ProxmoxDisk ?? template.Disk)).Ticks / TimeSpan.TicksPerSecond:x}"
        );

    /// <summary>
    /// Proxmox's guest type for a template's Windows: <c>win11</c> also covers Windows 10's successors, <c>win7</c>
    /// Windows 7.
    /// </summary>
    public static string GuestType(string os) =>
        os.Contains("Windows 11", StringComparison.OrdinalIgnoreCase) ? "win11"
        : os.Contains("Windows 7", StringComparison.OrdinalIgnoreCase) ? "win7"
        : "win10";

    /// <summary>
    /// The settings of a template's machine in Proxmox: the same PC as the QEMU provider's (q35, the x86-64-v2 processor
    /// Windows 11 requires, SATA or virtio disk and network card, a USB tablet, a plain display, the clock in local
    /// time), with the QEMU guest agent's channel, through which Proxmox reads the machine's address.
    /// </summary>
    public static List<KeyValuePair<string, string>> TemplateSettings(
        int vmid,
        string name,
        VmTemplate template,
        string storage,
        string imported,
        string bridge,
        int memoryMb,
        int cpus
    )
    {
        string disk = template.Virtio ? "virtio0" : "sata0";
        return
        [
            new("vmid", vmid.ToString(CultureInfo.InvariantCulture)),
            new("name", name),
            new("description", $"Unison template: {template.Os}"),
            new("ostype", GuestType(template.Os)),
            new("machine", "q35"),
            new("cpu", "x86-64-v2-AES"),
            new("cores", cpus.ToString(CultureInfo.InvariantCulture)),
            new("memory", memoryMb.ToString(CultureInfo.InvariantCulture)),
            new("balloon", "0"),
            new("localtime", "1"),
            new("vga", "std"),
            new("tablet", "1"),
            new("agent", "enabled=1"),
            new(disk, $"{storage}:0,import-from={imported},discard=on"),
            new("boot", "order=" + disk),
            new("net0", $"{(template.Virtio ? "virtio" : "e1000e")},bridge={bridge}"),
        ];
    }

    /// <summary>
    /// Imports a template to Proxmox once, as a Proxmox template its pools clone: its disk prepared for Proxmox (see
    /// <see cref="PrepareAsync"/>) is uploaded as a disk to import, a machine is made from it and turned into a
    /// template, and the upload deleted. A template imported before under the same name is left as it is. Answers the
    /// template's number in Proxmox.
    /// </summary>
    /// <param name="templateFolder">The template's folder; its disk must be prepared for Proxmox.</param>
    /// <param name="address">Proxmox's API address.</param>
    /// <param name="node">The node to import it to, where its pools' machines run.</param>
    /// <param name="token">The API token, <c>user@realm!name</c>.</param>
    /// <param name="secret">The token's secret.</param>
    /// <param name="fingerprint">The API certificate's SHA-256 fingerprint, or null to ask an authority.</param>
    /// <param name="storage">The storage its disk goes to: one that has linked clones and snapshots, such as LVM-thin or ZFS.</param>
    /// <param name="uploadStorage">The storage the disk is uploaded to first: a folder storage that takes disks to import.</param>
    /// <param name="bridge">The bridge its machines' network cards join.</param>
    /// <param name="progress">Told each step.</param>
    /// <param name="cancellation">Stops it.</param>
    public static async Task<int> ImportAsync(
        string templateFolder,
        string address,
        string node,
        string token,
        string secret,
        string? fingerprint,
        string storage,
        string uploadStorage,
        string bridge,
        Action<string> progress,
        CancellationToken cancellation = default
    )
    {
        templateFolder = Path.GetFullPath(templateFolder);
        VmTemplate template = VmTemplate.Load(templateFolder);
        if (template.ProxmoxDisk is null)
            throw new InvalidOperationException(
                $"{templateFolder} has no disk prepared for Proxmox yet: prepare it once with unison vm proxmox-import --virtio virtio-win.iso."
            );
        string name = TemplateName(templateFolder, template);
        using ProxmoxApi api = new(address, token, secret, fingerprint);
        JsonNode? existing = (await api.MachinesAsync(cancellation).ConfigureAwait(false)).FirstOrDefault(each =>
            (string?)each?["name"] == name
        );
        if (existing is not null)
        {
            progress($"{name} is in Proxmox already, as {existing["vmid"]}");
            return (int)existing["vmid"]!;
        }
        string upload = name + ".qcow2";
        progress($"uploading {template.ProxmoxDisk} to {uploadStorage} as {upload}");
        await api.UploadAsync(node, uploadStorage, "import", Path.Combine(templateFolder, template.ProxmoxDisk), upload, cancellation)
            .ConfigureAwait(false);
        string imported = $"{uploadStorage}:import/{upload}";
        try
        {
            int vmid = await api.NextIdAsync(cancellation).ConfigureAwait(false);
            progress($"making machine {vmid} from it on {storage}");
            await api.WaitAsync(
                    node,
                    await api.PostAsync(
                            $"nodes/{node}/qemu",
                            TemplateSettings(vmid, name, template, storage, imported, bridge, 4096, 2),
                            cancellation
                        )
                        .ConfigureAwait(false),
                    TimeSpan.FromMinutes(30),
                    cancellation
                )
                .ConfigureAwait(false);
            progress($"turning {vmid} into a template");
            await api.PostAsync($"nodes/{node}/qemu/{vmid}/template", null, cancellation).ConfigureAwait(false);
            for (int wait = 0; wait < 120; wait++)
            {
                JsonNode? made = (await api.MachinesAsync(cancellation).ConfigureAwait(false)).FirstOrDefault(each =>
                    (int?)each?["vmid"] == vmid
                );
                if ((int?)made?["template"] == 1)
                    return vmid;
                await Task.Delay(1000, cancellation).ConfigureAwait(false);
            }
            throw new IOException($"Proxmox did not turn {vmid} into a template.");
        }
        finally
        {
            try
            {
                await api.DeleteAsync(
                        $"nodes/{node}/storage/{uploadStorage}/content/{Uri.EscapeDataString(imported)}",
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Left in the upload storage, where it can be deleted by hand.
            }
        }
    }

    /// <summary>
    /// Installs on a copy of a template's disk what Proxmox needs to read a machine's address: the virtio serial driver
    /// and the QEMU guest agent, from a virtio-win disc. The copy boots once in QEMU on the server's computer with the
    /// disc and a virtio serial device, installs both over SSH and powers off; it is then flattened into a disk of its
    /// own beside the template's, named in <c>vm.json</c>. The template's own disk is not changed.
    /// </summary>
    /// <param name="templateFolder">The template's folder.</param>
    /// <param name="virtioIso">The virtio-win disc; for Windows 7, the release its build used (its drivers go by Windows version).</param>
    /// <param name="qemuFolder">The folder of QEMU's programs, when they are not on the path.</param>
    /// <param name="progress">Told each step.</param>
    /// <param name="cancellation">Stops it; the template is left as it was.</param>
    public static async Task<string> PrepareAsync(
        string templateFolder,
        string virtioIso,
        string? qemuFolder,
        Action<string> progress,
        CancellationToken cancellation = default
    )
    {
        templateFolder = Path.GetFullPath(templateFolder);
        VmTemplate template = VmTemplate.Load(templateFolder);
        string work = Path.Combine(templateFolder, "proxmox.preparing");
        await Qemu.DeleteAsync(work).ConfigureAwait(false);
        Directory.CreateDirectory(work);
        try
        {
            string layer = Path.Combine(work, "disk.qcow2");
            string qemuImg = Qemu.Program(qemuFolder, "qemu-img");
            await Qemu.RunAsync(
                    qemuImg,
                    ["create", "-q", "-f", "qcow2", "-b", Path.Combine(templateFolder, template.Disk), "-F", "qcow2", layer],
                    cancellation
                )
                .ConfigureAwait(false);
            int ssh = Qemu.FreePort();
            int qmp = Qemu.FreePort();
            List<string> arguments = Qemu.Machine(
                4096,
                2,
                layer,
                qmp,
                [$"tcp:127.0.0.1:{ssh}-:22"],
                offline: true,
                virtio: template.Virtio
            );
            arguments.AddRange([
                "-drive",
                $"file={Qemu.Escape(Path.GetFullPath(virtioIso))},if=none,id=virtio-win,media=cdrom,readonly=on",
                "-device",
                "ide-cd,drive=virtio-win,bus=sata.1",
                "-device",
                "virtio-serial-pci",
            ]);
            progress("starting the template with the virtio-win disc");
            await using QemuMachine machine = await QemuMachine
                .StartAsync(Qemu.Program(qemuFolder, "qemu-system-x86_64"), arguments, Path.Combine(work, "qemu.log"), qmp, cancellation)
                .ConfigureAwait(false);
            ComputerSetup setup = new("proxmox-prepare")
            {
                Endpoint = new SshEndpoint(
                    "127.0.0.1",
                    ssh,
                    template.User,
                    Path.Combine(templateFolder, template.IdentityFile),
                    Path.Combine(work, "known_hosts")
                ),
            };
            DateTime until = DateTime.UtcNow.AddMinutes(10);
            string why = "it did not answer";
            while (true)
            {
                try
                {
                    ComputerCheck check = await setup.CheckAsync(cancellation).ConfigureAwait(false);
                    if (check.SignedIn)
                        break;
                    why = $"{check.User} is not signed in";
                }
                catch (IOException exception)
                {
                    why = exception.Message;
                }
                if (DateTime.UtcNow >= until)
                    throw new TimeoutException($"The template's desktop did not come in 10 minutes: {why}");
                await Task.Delay(TimeSpan.FromSeconds(2), cancellation).ConfigureAwait(false);
            }
            progress("installing the virtio serial driver and the QEMU guest agent");
            progress((await setup.RunAsync(AgentScript, cancellation).ConfigureAwait(false)).Trim());
            await machine.WaitPoweredOffAsync(TimeSpan.FromSeconds(2), null, cancellation).ConfigureAwait(false);
            await machine.DisposeAsync().ConfigureAwait(false);
            string name = Path.ChangeExtension(template.Disk, null) + "-proxmox.qcow2";
            string partial = Path.Combine(work, name);
            progress($"writing {name}");
            await Qemu.RunAsync(qemuImg, ["convert", "-O", "qcow2", layer, partial], cancellation).ConfigureAwait(false);
            File.Move(partial, Path.Combine(templateFolder, name), true);
            await File.WriteAllTextAsync(
                    Path.Combine(templateFolder, VmTemplate.FileName),
                    System.Text.Json.JsonSerializer.Serialize(template with { ProxmoxDisk = name }, ServerJson.Default.VmTemplate),
                    cancellation
                )
                .ConfigureAwait(false);
            return Path.Combine(templateFolder, name);
        }
        finally
        {
            await Qemu.DeleteAsync(work).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Finds the virtio-win disc, trusts the publisher of its serial driver (an installer without a person cannot say yes
    /// to it, and Windows 7 refuses the driver until then), adds the driver (pnputil's old syntax, which Windows 7 also
    /// knows) and checks the serial device has it, installs the guest agent's package and powers off. Windows PowerShell
    /// 2.0 syntax, for Windows 7.
    /// </summary>
    public const string AgentScript = """
        $disc = Get-PSDrive -PSProvider FileSystem | Where-Object { Test-Path (Join-Path $_.Root 'guest-agent\qemu-ga-x86_64.msi') } | Select-Object -First 1
        if (-not $disc) { throw 'The virtio-win disc is not in the machine.' }
        $version = [Environment]::OSVersion.Version
        $names = if ($version.Major -eq 6 -and $version.Minor -eq 1) { @('w7') } elseif ($version.Build -ge 22000) { @('w11', 'w10') } else { @('w10') }
        $driver = $names | ForEach-Object { Join-Path $disc.Root "vioserial\$_\amd64\vioser.inf" } | Where-Object { Test-Path $_ } | Select-Object -First 1
        if (-not $driver) { throw "The disc has no virtio serial driver for Windows $version." }
        $catalog = Get-ChildItem (Split-Path $driver) -Filter *.cat | Select-Object -First 1
        $publisher = (Get-AuthenticodeSignature $catalog.FullName).SignerCertificate
        $trusted = New-Object Security.Cryptography.X509Certificates.X509Store 'TrustedPublisher', 'LocalMachine'
        $trusted.Open('ReadWrite'); $trusted.Add($publisher); $trusted.Close()
        $added = & pnputil.exe -i -a $driver 2>&1 | Out-String
        $serial = @(Get-WmiObject Win32_PnPEntity | Where-Object { $_.DeviceID -like 'PCI\VEN_1AF4&DEV_1003*' -or $_.DeviceID -like 'PCI\VEN_1AF4&DEV_1043*' })
        if ($serial.Count -eq 0) { throw 'The machine has no virtio serial device.' }
        if ($serial[0].ConfigManagerErrorCode -ne 0) { throw "The virtio serial driver did not install: $added" }
        $package = Join-Path $disc.Root 'guest-agent\qemu-ga-x86_64.msi'
        $install = Start-Process msiexec.exe -ArgumentList @('/i', "`"$package`"", '/qn', '/norestart') -Wait -PassThru
        if ($install.ExitCode -ne 0 -and $install.ExitCode -ne 3010) { throw "The guest agent did not install: $($install.ExitCode)" }
        if (-not (Get-Service -Name QEMU-GA -ErrorAction SilentlyContinue)) { throw 'The guest agent service is missing after its install.' }
        "driver: $driver; guest agent installed"
        & shutdown.exe /s /t 5 /f | Out-Null
        """;
}
