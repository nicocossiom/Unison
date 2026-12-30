using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;
using Unison.Server;
using Unison.Server.VirtualMachines;
using Xunit;

namespace Unison.Tests;

/// <summary>The Hyper-V provider's parts that need no Hyper-V: the scripts it builds, its configuration and its errors.</summary>
public sealed class HyperVTests
{
    [Fact]
    [Trait("Speed", "Fast")]
    public void Pools_and_templates_read_their_Hyper_V_options_and_schema()
    {
        string work = Path.GetTempPath();
        Assert.IsType<HyperVProvider>(VmProviders.Create(new VmPoolConfig("win11", "templates/win11", Provider: "hyperv"), work));
        Assert.IsType<HyperVProvider>(VmProviders.Create(new VmPoolConfig("win11", "templates/win11", Provider: "HyperV"), work));
        Assert.IsType<QemuProvider>(VmProviders.Create(new VmPoolConfig("win11", "templates/win11"), work));
        ArgumentException unknown = Assert.Throws<ArgumentException>(() =>
            VmProviders.Create(new VmPoolConfig("win11", "templates/win11", Provider: "vmware"), work)
        );
        Assert.Contains("qemu, hyperv", unknown.Message, StringComparison.Ordinal);

        JsonObject poolSchema = JsonNode.Parse(ConfigSchema.Json)!["properties"]!["vms"]!["items"]!["properties"]!.AsObject();
        Assert.Equal(
            ["qemu", "hyperv", "libvirt", "proxmox"],
            poolSchema["provider"]!["enum"]!.AsArray().Select(each => (string)each!).ToArray()
        );
        Assert.Contains("Hyper-V Administrators", (string)poolSchema["provider"]!["description"]!, StringComparison.Ordinal);
        Assert.Contains("Default Switch", (string)poolSchema["switch"]!["description"]!, StringComparison.Ordinal);

        VmPoolConfig pool = JsonSerializer.Deserialize<VmPoolConfig>(
            """{ "name": "win11", "template": "t", "provider": "hyperv", "switch": "Lab" }""",
            Rpc.JsonOptions()
        )!;
        Assert.Equal("hyperv", pool.Provider);
        Assert.Equal("Lab", pool.Switch);

        string folder = Directory.CreateTempSubdirectory("unison-hyperv-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(folder, VmTemplate.FileName),
                """{ "disk": "disk.qcow2", "user": "tester", "identityFile": "id_ed25519", "os": "Windows 11 Pro", "hyperVDisk": "disk.vhdx" }"""
            );
            Assert.Equal("disk.vhdx", VmTemplate.Load(folder).HyperVDisk);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    [Trait("Speed", "Fast")]
    public void Problems_failures_names_and_checkpoints_are_described_plainly()
    {
        string off = HyperV.Problem("Missing", module: false, allowed: false, @"LAB\tester")!;
        Assert.StartsWith("Hyper-V is off on the server's computer", off, StringComparison.Ordinal);
        Assert.Contains(@"LAB\tester to Hyper-V Administrators", off, StringComparison.Ordinal);
        Assert.StartsWith("Hyper-V is off", HyperV.Problem("Running", module: false, allowed: true, "u")!, StringComparison.Ordinal);
        Assert.Contains("(vmms) is stopped", HyperV.Problem("Stopped", module: true, allowed: true, "u")!, StringComparison.Ordinal);

        string rights = HyperV.Problem("Running", module: true, allowed: false, @"LAB\tester")!;
        Assert.StartsWith(@"LAB\tester is not in Hyper-V Administrators", rights, StringComparison.Ordinal);
        Assert.Contains("-SID S-1-5-32-578", rights, StringComparison.Ordinal);
        Assert.Null(HyperV.Problem("Running", module: true, allowed: true, "u"));

        Assert.StartsWith(
            "Hyper-V refused the server's user: add it to Hyper-V Administrators",
            HyperV.Failure(
                "You do not have the required permission to complete this task. Contact the administrator of the authorization policy for the computer 'PC'."
            ),
            StringComparison.Ordinal
        );
        Assert.Equal("Hyper-V failed: The file is in use.", HyperV.Failure("The file is in use.\r\n"));

        string first = HyperV.MachineName("win11", @"C:\servers\a", 0);
        Assert.Matches("^unison-win11-[0-9a-f]{6}-0$", first);
        Assert.Equal(first, HyperV.MachineName("win11", @"C:\SERVERS\A", 0));
        Assert.NotEqual(first, HyperV.MachineName("win11", @"C:\servers\b", 0));
        Assert.EndsWith("-1", HyperV.MachineName("win11", @"C:\servers\a", 1), StringComparison.Ordinal);

        DateTime written = new(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);
        string notes = HyperV.Notes(written, 4096, 2, HyperV.DefaultSwitch, "172.20.0.1");
        Assert.Equal(notes, HyperV.Notes(written, 4096, 2, HyperV.DefaultSwitch, "172.20.0.1"));
        Assert.NotEqual(notes, HyperV.Notes(written.AddSeconds(1), 4096, 2, HyperV.DefaultSwitch, "172.20.0.1"));
        Assert.NotEqual(notes, HyperV.Notes(written, 8192, 2, HyperV.DefaultSwitch, "172.20.0.1"));
        Assert.NotEqual(notes, HyperV.Notes(written, 4096, 4, HyperV.DefaultSwitch, "172.20.0.1"));
        Assert.NotEqual(notes, HyperV.Notes(written, 4096, 2, HyperV.DefaultSwitch, "172.31.0.1"));
    }

    [Fact]
    [Trait("Speed", "Fast")]
    public void Scripts_build_disks_checkpoints_addresses_screenshots_and_arguments()
    {
        Assert.Equal("'C:\\it''s there'", HyperV.Quote("C:\\it's there"));
        string quoted = HyperV.CreateScript("unison-a-0", @"C:\work\o'neil", @"C:\t\disk.vhdx", 4096, 2, "Default Switch");
        Assert.Contains(@"Join-Path 'C:\work\o''neil' 'disk.vhdx'", quoted, StringComparison.Ordinal);

        string create = HyperV.CreateScript("unison-win11-abc123-0", @"C:\work\vm", @"C:\templates\win11\disk.vhdx", 6144, 3, "Lab");
        Assert.Contains(@"New-VHD -Path $disk -ParentPath 'C:\templates\win11\disk.vhdx' -Differencing", create, StringComparison.Ordinal);
        Assert.Contains(
            "New-VM -Name 'unison-win11-abc123-0' -Generation 1 -MemoryStartupBytes 6144MB -VHDPath $disk",
            create,
            StringComparison.Ordinal
        );
        Assert.Contains("-SwitchName 'Lab'", create, StringComparison.Ordinal);
        Assert.Contains(
            "-ProcessorCount 3 -StaticMemory -CheckpointType Standard -AutomaticCheckpointsEnabled $false",
            create,
            StringComparison.Ordinal
        );
        Assert.EndsWith("Start-VM -VM $vm", create.TrimEnd(), StringComparison.Ordinal);

        string reset = HyperV.ResetScript("unison-a-0");
        Assert.Contains("Stop-VM -VM $vm -TurnOff -Force", reset, StringComparison.Ordinal);
        Assert.Contains("Restore-VMSnapshot -VMName 'unison-a-0' -Name 'desktop' -Confirm:$false", reset, StringComparison.Ordinal);
        Assert.DoesNotContain("Start-VM", reset, StringComparison.Ordinal);
        string resume = HyperV.ResumeScript("unison-a-0");
        Assert.StartsWith(reset, resume, StringComparison.Ordinal);
        Assert.EndsWith("Start-VM -Name 'unison-a-0'", resume, StringComparison.Ordinal);
        string checkpoint = HyperV.CheckpointScript("unison-a-0", "n");
        Assert.Contains("Checkpoint-VM -Name 'unison-a-0' -SnapshotName 'desktop'", checkpoint, StringComparison.Ordinal);
        Assert.Contains("Set-VM -Name 'unison-a-0' -Notes 'n'", checkpoint, StringComparison.Ordinal);
        Assert.Contains("Remove-VM -VM $vm -Force", HyperV.RemoveScript("unison-a-0"), StringComparison.Ordinal);

        string address = HyperV.AddressScript("unison-a-0", TimeSpan.FromMinutes(5));
        Assert.Contains("AddSeconds(300)", address, StringComparison.Ordinal);
        Assert.Contains("(Get-VMNetworkAdapter -VM $vm).IPAddresses", address, StringComparison.Ordinal);
        Assert.Contains("-notlike '169.254.*'", address, StringComparison.Ordinal);
        string state = HyperV.StateScript("unison-a-0", "Default Switch");
        Assert.Contains("Get-VMSwitch -Name 'Default Switch'", state, StringComparison.Ordinal);
        Assert.Contains("-InterfaceAlias 'vEthernet (Default Switch)'", state, StringComparison.Ordinal);
        Assert.Contains("ConvertTo-Json -Compress", state, StringComparison.Ordinal);

        string screenshot = HyperV.ScreenshotScript("unison-a-0", @"C:\results\a.png");
        Assert.Contains("GetVirtualSystemThumbnailImage", screenshot, StringComparison.Ordinal);
        Assert.Contains("Format16bppRgb565", screenshot, StringComparison.Ordinal);
        Assert.Contains(@"$bitmap.Save('C:\results\a.png'", screenshot, StringComparison.Ordinal);

        string[] arguments = HyperV.Arguments("Get-VM");
        Assert.Equal(["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand"], arguments[..^1]);
        string decoded = Encoding.Unicode.GetString(Convert.FromBase64String(arguments[^1]));
        Assert.Equal(HyperV.Wrap("Get-VM"), decoded);
        Assert.StartsWith("$ErrorActionPreference = 'Stop'", decoded, StringComparison.Ordinal);
        Assert.Contains("[Console]::Error.WriteLine($_.Exception.Message)", decoded, StringComparison.Ordinal);
        Assert.Contains("exit 1", decoded, StringComparison.Ordinal);

        Assert.Equal(
            ["convert", "-O", "vhdx", "-o", "subformat=dynamic", @"C:\t\disk.qcow2", @"C:\t\disk.vhdx"],
            HyperV.ConvertArguments(@"C:\t\disk.qcow2", @"C:\t\disk.vhdx")
        );
    }

    [Fact]
    public async Task A_template_without_a_VHDX_says_how_to_make_one()
    {
        if (!OperatingSystem.IsWindows())
            return;
        string folder = Directory.CreateTempSubdirectory("unison-hyperv-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(folder, VmTemplate.FileName),
                """{ "disk": "disk.qcow2", "user": "tester", "identityFile": "id_ed25519", "os": "Windows 11 Pro" }"""
            );
            HyperVProvider provider = new(new VmPoolConfig("win11", folder, Provider: "hyperv"), folder);
            Exception refused = await Assert.ThrowsAnyAsync<Exception>(() => provider.StartAsync("win11-1", HostProtocol.DefaultPort));
            // Either Hyper-V cannot be used by the current user, which says so first, or the template lacks its disk.
            Assert.True(
                refused.Message.Contains("vm vhdx", StringComparison.Ordinal)
                    || refused.Message.Contains("Hyper-V Administrators", StringComparison.Ordinal)
                    || refused.Message.Contains("Hyper-V is off", StringComparison.Ordinal),
                refused.Message
            );
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task A_template_gets_an_ordinary_VHDX_named_in_its_vm_json()
    {
        // Runs where QEMU is installed where the VM tools put it; QEMU on the path is not looked for.
        string qemu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unison-VM", "qemu");
        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(qemu, "qemu-img.exe")))
            return;
        string folder = Directory.CreateTempSubdirectory("unison-hyperv-").FullName;
        try
        {
            System.Diagnostics.Process create = System.Diagnostics.Process.Start(
                Path.Combine(qemu, "qemu-img.exe"),
                ["create", "-q", "-f", "qcow2", Path.Combine(folder, "disk.qcow2"), "1G"]
            )!;
            await create.WaitForExitAsync();
            File.WriteAllText(
                Path.Combine(folder, VmTemplate.FileName),
                """{ "disk": "disk.qcow2", "user": "tester", "identityFile": "id_ed25519", "os": "Windows 11 Pro", "virtio": true }"""
            );
            string vhdx = await HyperV.ConvertTemplateAsync(folder, qemu);
            Assert.Equal(Path.Combine(folder, "disk.vhdx"), vhdx);
            Assert.False(File.GetAttributes(vhdx).HasFlag(FileAttributes.SparseFile));
            Assert.False(File.Exists(vhdx + ".converting"));
            VmTemplate template = VmTemplate.Load(folder);
            Assert.Equal("disk.vhdx", template.HyperVDisk);
            Assert.True(template.Virtio);
            Assert.Equal("disk.qcow2", template.Disk);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Every_script_parses_and_PowerShell_runs_and_reports_failures()
    {
        if (!OperatingSystem.IsWindows())
            return;
        string[] scripts =
        [
            HyperV.PresenceScript,
            HyperV.StateScript("unison-a-0", "Default Switch"),
            HyperV.CreateScript("unison-a-0", @"C:\work\o'neil", @"C:\t\disk.vhdx", 4096, 2, "Default Switch"),
            HyperV.AddressScript("unison-a-0", TimeSpan.FromMinutes(5)),
            HyperV.CheckpointScript("unison-a-0", HyperV.Notes(DateTime.UtcNow, 4096, 2, "Default Switch", "172.20.0.1")),
            HyperV.ResetScript("unison-a-0"),
            HyperV.ResumeScript("unison-a-0"),
            HyperV.RemoveScript("unison-a-0"),
            HyperV.ScreenshotScript("unison-a-0", @"C:\results\a.png"),
        ];
        string literals = string.Join(", ", scripts.Select(script => HyperV.Quote(HyperV.Wrap(script))));
        string check =
            $"$bad = @(); foreach ($s in @({literals})) {{ $e = $null; [void][System.Management.Automation.Language.Parser]::ParseInput($s, [ref]$null, [ref]$e); $bad += $e | ForEach-Object {{ $_.Message }} }}; if ($bad.Count -gt 0) {{ throw ($bad -join '; ') }}; 2 + 2";
        Task<string> parsed = HyperV.RunAsync(null, check, default);
        Task<IOException> failure = Assert.ThrowsAsync<IOException>(() => HyperV.RunAsync(null, "throw 'The file is in use.'", default));
        Assert.Equal("4", (await parsed).Trim());
        Assert.Equal("Hyper-V failed: The file is in use.", (await failure).Message);
    }
}
