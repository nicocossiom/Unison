using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Protocol;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// Builds a template with QEMU: installs Windows from its ISO with no one at the keyboard, with a user who signs in by
/// itself, an SSH server that accepts only the template's own key, and the host's port open. Then it starts a machine
/// from it to check that it can be reached.
/// </summary>
public static class QemuTemplate
{
    private const string User = "tester";
    private const string Key = "id_ed25519";

    /// <summary>Builds a template into an empty folder.</summary>
    /// <param name="iso">The Windows installation ISO.</param>
    /// <param name="openSsh">Microsoft's OpenSSH: its installer (<c>OpenSSH-Win64-*.msi</c>) or its zip (<c>OpenSSH-Win64.zip</c>), which also runs on Windows 7.</param>
    /// <param name="output">The folder to build it in; it must not hold a template already.</param>
    /// <param name="edition">The edition to install, as the ISO names it.</param>
    /// <param name="program">The folder of QEMU's programs, when they are not on the path.</param>
    /// <param name="installers">A folder of installers (<c>.msi</c>, or <c>.exe</c> taking <c>/install /quiet /norestart</c>; on Windows 7 <c>/q /norestart</c>, which the .NET Framework installer takes) run at the first sign-in, and of Windows updates (<c>.msu</c>, <c>.cab</c>) added to Windows before it first starts; each kind in name order.</param>
    /// <param name="host">The host's folder, placed where a run deploys it and compiled ahead of time, so runs need not copy it.</param>
    /// <param name="core">Strips Windows to what tests need: no Defender, store apps, OneDrive, Windows Update, telemetry, search indexing or maintenance tasks. The machine is started once more from the ISO to do it offline, except with a <paramref name="setup"/> ISO: that newer Windows would leave the disk needing a check at every start of the older one.</param>
    /// <param name="virtio">The virtio-win driver ISO: the template then gets virtio disk and network drivers, and its machines use those devices.</param>
    /// <param name="setup">An installation ISO of a newer Windows whose Windows PE writes the image of <paramref name="iso"/> to the disk, for a Windows whose own cannot (Windows 7).</param>
    /// <param name="progress">Hears what it is doing.</param>
    /// <param name="cancellation">Stops it; the machine is stopped and the folder left as it was.</param>
    public static async Task BuildAsync(
        string iso,
        string openSsh,
        string output,
        string edition = "Windows 11 Pro",
        string? program = null,
        string? installers = null,
        string? host = null,
        bool core = false,
        string? virtio = null,
        string? setup = null,
        Action<string>? progress = null,
        CancellationToken cancellation = default
    )
    {
        iso = Path.GetFullPath(iso);
        openSsh = Path.GetFullPath(openSsh);
        output = Path.GetFullPath(output);
        if (!File.Exists(iso))
            throw new FileNotFoundException($"No ISO at {iso}.");
        if (!File.Exists(openSsh))
            throw new FileNotFoundException($"No OpenSSH installer at {openSsh}.");
        if (installers is not null && !Directory.Exists(installers))
            throw new DirectoryNotFoundException($"No installers folder at {installers}.");
        if (host is not null && !Directory.Exists(host))
            throw new DirectoryNotFoundException($"No host folder at {host}.");
        if (virtio is not null)
        {
            virtio = Path.GetFullPath(virtio);
            if (!File.Exists(virtio))
                throw new FileNotFoundException($"No virtio driver ISO at {virtio}.");
        }
        if (setup is not null)
        {
            setup = Path.GetFullPath(setup);
            if (!File.Exists(setup))
                throw new FileNotFoundException($"No setup ISO at {setup}.");
        }
        if (File.Exists(Path.Combine(output, VmTemplate.FileName)))
            throw new InvalidOperationException($"{output} already holds a template.");
        Directory.CreateDirectory(output);

        progress?.Invoke("Making the template's SSH key");
        string key = Path.Combine(output, Key);
        foreach (string old in new[] { key, key + ".pub" })
            File.Delete(old);
        await Qemu.RunAsync("ssh-keygen", ["-q", "-t", "ed25519", "-N", "", "-C", "unison-vm", "-f", key], cancellation)
            .ConfigureAwait(false);
        Qemu.Protect(key);

        string answers = Path.Combine(output, "answers");
        Directory.CreateDirectory(answers);
        string password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        bool seven = DriverFolder(edition) == "w7";
        if (seven)
            await File.WriteAllTextAsync(
                    Path.Combine(answers, "SetupComplete.cmd"),
                    SetupCompleteScript(password).ReplaceLineEndings("\r\n"),
                    cancellation
                )
                .ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(answers, "autounattend.xml"), AnswerFile(edition, password), cancellation)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(answers, "unison-setup.ps1"), seven ? Windows7SetupScript : SetupScript, cancellation)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(answers, "unison-pe.cmd"), PeScript(edition).ReplaceLineEndings("\r\n"), cancellation)
            .ConfigureAwait(false);
        if (core)
        {
            await File.WriteAllTextAsync(Path.Combine(answers, "unison-core.ps1"), seven ? Windows7CoreScript : CoreScript, cancellation)
                .ConfigureAwait(false);
        }
        File.Copy(key + ".pub", Path.Combine(answers, "authorized_keys"), true);
        if (openSsh.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ExtractFolder(openSsh, Path.Combine(answers, "openssh"));
        else
            File.Copy(openSsh, Path.Combine(answers, "openssh.msi"), true);
        if (installers is not null)
            CopyFolder(installers, Path.Combine(answers, "install"));
        if (host is not null)
            CopyFolder(host, Path.Combine(answers, "host"));

        string disk = Path.Combine(output, "disk.qcow2");
        File.Delete(disk);
        await Qemu.RunAsync(Qemu.Program(program, "qemu-img"), ["create", "-q", "-f", "qcow2", disk, "64G"], cancellation)
            .ConfigureAwait(false);

        int qmp = Qemu.FreePort();
        // Two processors: installed Windows stopped WHPX at its first start with four. Offline, so that setup does not
        // fetch updates.
        // SSH is forwarded once the setup script has installed it, to look inside a build that seems stuck.
        int ssh = Qemu.FreePort();
        List<string> Arguments(int cdBootIndex)
        {
            List<string> arguments = Qemu.Machine(
                4096,
                2,
                disk,
                qmp,
                [$"tcp:127.0.0.1:{ssh}-:22"],
                offline: true,
                virtio: virtio is not null
            );
            arguments.AddRange([
                "-drive",
                $"file={Qemu.Escape(setup ?? iso)},if=none,id=setup,media=cdrom,readonly=on",
                "-device",
                $"ide-cd,drive=setup,bus=sata.1,bootindex={cdBootIndex}",
                "-blockdev",
                $"driver=vvfat,node-name=answers,dir={Qemu.Escape(answers)},read-only=on",
                "-device",
                "usb-storage,drive=answers,removable=on",
                "-name",
                "template",
            ]);
            if (virtio is not null)
                arguments.AddRange([
                    "-drive",
                    $"file={Qemu.Escape(virtio)},if=none,id=drivers,media=cdrom,readonly=on",
                    "-device",
                    "ide-cd,drive=drivers,bus=sata.2",
                ]);
            if (setup is not null)
                arguments.AddRange([
                    "-drive",
                    $"file={Qemu.Escape(iso)},if=none,id=image,media=cdrom,readonly=on",
                    "-device",
                    "ide-cd,drive=image,bus=sata.3",
                ]);
            return arguments;
        }
        string log = Path.Combine(output, "install.log");
        Stopwatch took = Stopwatch.StartNew();

        // Runs the machine until it powers itself off; how many times it restarted.
        async Task<int> RunAsync(List<string> arguments, TimeSpan limit, string doing, bool pressKeys)
        {
            await using QemuMachine machine = await QemuMachine
                .StartAsync(Qemu.Program(program, "qemu-system-x86_64"), arguments, log, qmp, cancellation)
                .ConfigureAwait(false);
            Stopwatch running = Stopwatch.StartNew();
            DateTime nextPicture = DateTime.UtcNow.AddMinutes(1);
            await machine
                .WaitPoweredOffAsync(
                    TimeSpan.FromSeconds(pressKeys ? 1 : 5),
                    async () =>
                    {
                        if (running.Elapsed > limit)
                            throw new TimeoutException(
                                $"{doing} did not finish in {limit.TotalMinutes:0} minutes: progress.png shows where it stopped."
                            );
                        // Started from the ISO with Windows on the disk, its boot program asks for a key press first.
                        if (pressKeys && running.Elapsed < TimeSpan.FromSeconds(20))
                            await machine.PressKeyAsync("ret", cancellation).ConfigureAwait(false);
                        if (DateTime.UtcNow < nextPicture)
                            return;
                        nextPicture = DateTime.UtcNow.AddMinutes(1);
                        try
                        {
                            await machine.ScreenshotAsync(Path.Combine(output, "progress.png"), cancellation).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is IOException or InvalidOperationException)
                        {
                            // It is restarting.
                        }
                        progress?.Invoke(
                            $"Still {doing.ToLowerInvariant()} ({took.Elapsed.TotalMinutes:0} min, {machine.Restarts} restarts)"
                        );
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            return machine.Restarts;
        }

        progress?.Invoke(
            $"Installing Windows: this takes a while; progress.png shows the screen; after the first sign-in: ssh -i {key} -p {ssh} {User}@127.0.0.1"
        );
        // Setup restarts the machine several times, and ends by powering it off. The Windows PE stage restarts the
        // machine when it has written Windows to the disk, and powers it off when it failed.
        if (await RunAsync(Arguments(cdBootIndex: 2), TimeSpan.FromHours(2), "Installing", pressKeys: false).ConfigureAwait(false) == 0)
            throw new InvalidOperationException("The Windows PE stage failed: progress.png shows its log.");
        progress?.Invoke($"Installed in {took.Elapsed.TotalMinutes:0} min");
        // A newer Windows upgrades the NTFS log of every disk it writes, and Windows 7 then checks the disk at each start:
        // with a setup ISO, Windows 7 is the last to write it and the strip is only done online.
        if (core && setup is null)
        {
            progress?.Invoke("Stripping Windows offline, started from the ISO");
            await RunAsync(Arguments(cdBootIndex: 0), TimeSpan.FromMinutes(45), "Stripping", pressKeys: true).ConfigureAwait(false);
            progress?.Invoke($"Stripped; {took.Elapsed.TotalMinutes:0} min in all");
        }
        Directory.Delete(answers, true);

        VmTemplate template = new("disk.qcow2", User, Key, core ? edition + " (core)" : edition, virtio is not null);
        await File.WriteAllTextAsync(
                Path.Combine(output, VmTemplate.FileName),
                JsonSerializer.Serialize(template, ServerJson.Default.VmTemplate),
                cancellation
            )
            .ConfigureAwait(false);
    }

    /// <summary>Extracts a zip whose files sit in one top folder into the folder given, without that top folder.</summary>
    private static void ExtractFolder(string zip, string to)
    {
        using ZipArchive archive = ZipFile.OpenRead(zip);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            int slash = entry.FullName.IndexOf('/', StringComparison.Ordinal);
            if (entry.Name.Length == 0 || slash < 0)
                continue;
            string target = Path.Combine(to, entry.FullName[(slash + 1)..]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, true);
        }
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    /// <summary>
    /// Runs once, at the user's first sign-in: installs the SSH server for the template's key, turns the firewall off,
    /// keeps the screen on and Windows Update off, runs the installers given, places the host where runs deploy it and
    /// compiles it ahead of time, strips Windows when asked, then shuts the machine down.
    /// </summary>
    private const string SetupScript = """
        $ErrorActionPreference = 'Stop'
        Start-Transcript -Path C:\unison-setup.log
        try {
            $here = Split-Path -Parent $MyInvocation.MyCommand.Path
            $install = Start-Process msiexec.exe -ArgumentList '/i', "`"$here\openssh.msi`"", '/qn', '/norestart' -Wait -PassThru
            if ($install.ExitCode -ne 0) { throw "The OpenSSH installer failed with $($install.ExitCode)" }
            $keys = Join-Path $env:ProgramData 'ssh\administrators_authorized_keys'
            Copy-Item "$here\authorized_keys" $keys -Force
            icacls.exe $keys /inheritance:r /grant '*S-1-5-32-544:F' '*S-1-5-18:F' | Out-Null
            Set-Service sshd -StartupType Automatic
            Start-Service sshd
            New-NetFirewallRule -DisplayName 'SSH' -Direction Inbound -Protocol TCP -LocalPort 22 -Action Allow -Profile Any | Out-Null
            New-NetFirewallRule -DisplayName 'Unison Host' -Direction Inbound -Protocol TCP -LocalPort 47900 -Action Allow -Profile Any | Out-Null
            powercfg.exe /change monitor-timeout-ac 0
            powercfg.exe /change standby-timeout-ac 0
            powercfg.exe /hibernate off
            net.exe accounts /maxpwage:unlimited | Out-Null
            New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization' -Force | Out-Null
            Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization' -Name NoLockScreen -Value 1 -Type DWord
            New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' -Force | Out-Null
            Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' -Name NoAutoUpdate -Value 1 -Type DWord
            Set-ItemProperty -Path 'HKCU:\Control Panel\Desktop' -Name ScreenSaveActive -Value 0
            # A throwaway machine reached only through loopback forwards: the firewall only gets in the way.
            Set-NetFirewallProfile -Profile Domain, Private, Public -Enabled False
            $installers = Join-Path $here 'install'
            if (Test-Path $installers) {
                foreach ($file in Get-ChildItem $installers -File | Sort-Object Name) {
                    Write-Output "$(Get-Date -Format HH:mm:ss) Installing $($file.Name)"
                    $arguments = if ($file.Extension -eq '.msi') { @('/i', "`"$($file.FullName)`"", '/qn', '/norestart') } else { @('/install', '/quiet', '/norestart') }
                    $program = if ($file.Extension -eq '.msi') { 'msiexec.exe' } else { $file.FullName }
                    $run = Start-Process $program -ArgumentList $arguments -Wait -PassThru
                    if ($run.ExitCode -notin 0, 3010) { throw "$($file.Name) failed with $($run.ExitCode)" }
                }
            }
            $hostFiles = Join-Path $here 'host'
            if (Test-Path $hostFiles) {
                $deployed = Join-Path $env:LOCALAPPDATA 'Unison\Automation\deployed\host'
                New-Item -ItemType Directory -Path $deployed -Force | Out-Null
                Copy-Item "$hostFiles\*" $deployed -Recurse -Force
                $ngen = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\ngen.exe'
                Get-ChildItem $deployed -Filter *.exe | ForEach-Object { & $ngen install $_.FullName /nologo /silent | Out-Null }
            }
            # Compile now what .NET would compile in the background later, so that PowerShell and other .NET programs
            # start quickly from the first run.
            foreach ($bits in 'Framework64', 'Framework') {
                & (Join-Path $env:WINDIR "Microsoft.NET\$bits\v4.0.30319\ngen.exe") executeQueuedItems /nologo /silent | Out-Null
            }
            if (Test-Path "$here\unison-core.ps1") {
                try { & "$here\unison-core.ps1" } catch { "The strip stopped early: $_" }
            }
            'ready' | Set-Content C:\unison-ready.txt
        } finally {
            Stop-Transcript
            shutdown.exe /s /t 15 /f
        }
        """;

    /// <summary>
    /// <see cref="SetupScript"/> for Windows 7, on its Windows PowerShell 2.0, started from the disk by a task (see
    /// <see cref="SetupCompleteScript"/>): OpenSSH from its zip, put on the path for sshd's SFTP server; the firewall off
    /// with netsh; no question about the network's location; then it deletes the task and its own files.
    /// </summary>
    private const string Windows7SetupScript = """
        $ErrorActionPreference = 'Stop'
        Start-Transcript -Path C:\unison-setup.log
        $here = Split-Path -Parent $MyInvocation.MyCommand.Path
        try {
            if (Test-Path "$here\openssh.msi") {
                $install = Start-Process msiexec.exe -ArgumentList '/i', "`"$here\openssh.msi`"", '/qn', '/norestart' -Wait -PassThru
                if ($install.ExitCode -ne 0) { throw "The OpenSSH installer failed with $($install.ExitCode)" }
            } else {
                # The zip's own install script needs a newer PowerShell: the service is made as it makes it.
                $ssh = Join-Path $env:ProgramFiles 'OpenSSH'
                Copy-Item "$here\openssh" $ssh -Recurse -Force
                New-Service -Name sshd -DisplayName 'OpenSSH SSH Server' -BinaryPathName "`"$ssh\sshd.exe`"" -StartupType Automatic | Out-Null
                sc.exe privs sshd SeAssignPrimaryTokenPrivilege/SeTcbPrivilege/SeBackupPrivilege/SeRestorePrivilege/SeImpersonatePrivilege | Out-Null
                # sshd finds its SFTP server by name on the path, from the next start of Windows.
                [Environment]::SetEnvironmentVariable('Path', [Environment]::GetEnvironmentVariable('Path', 'Machine') + ";$ssh", 'Machine')
            }
            Set-Service sshd -StartupType Automatic
            Start-Service sshd
            $keys = Join-Path $env:ProgramData 'ssh\administrators_authorized_keys'
            New-Item -ItemType Directory -Path (Split-Path $keys) -Force | Out-Null
            Copy-Item "$here\authorized_keys" $keys -Force
            icacls.exe $keys /inheritance:r /grant '*S-1-5-32-544:F' '*S-1-5-18:F' | Out-Null
            # A throwaway machine reached only through loopback forwards: the firewall only gets in the way.
            netsh.exe advfirewall set allprofiles state off | Out-Null
            powercfg.exe -change -monitor-timeout-ac 0
            powercfg.exe -change -standby-timeout-ac 0
            powercfg.exe -hibernate off
            net.exe accounts /maxpwage:unlimited | Out-Null
            New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization' -Force | Out-Null
            Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization' -Name NoLockScreen -Value 1 -Type DWord
            # No question about the network's location at each start (Windows 7 asks in a window).
            New-Item -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Network\NewNetworkWindowOff' -Force | Out-Null
            New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' -Force | Out-Null
            Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' -Name NoAutoUpdate -Value 1 -Type DWord
            Set-ItemProperty -Path 'HKCU:\Control Panel\Desktop' -Name ScreenSaveActive -Value 0
            $installers = Join-Path $here 'install'
            if (Test-Path $installers) {
                foreach ($file in @(Get-ChildItem $installers | Where-Object { '.msi', '.exe' -contains $_.Extension } | Sort-Object Name)) {
                    Write-Output "$(Get-Date -Format HH:mm:ss) Installing $($file.Name)"
                    $arguments = if ($file.Extension -eq '.msi') { @('/i', "`"$($file.FullName)`"", '/qn', '/norestart') } else { @('/q', '/norestart') }
                    $program = if ($file.Extension -eq '.msi') { 'msiexec.exe' } else { $file.FullName }
                    $run = Start-Process $program -ArgumentList $arguments -Wait -PassThru
                    if (@(0, 3010) -notcontains $run.ExitCode) { throw "$($file.Name) failed with $($run.ExitCode)" }
                }
            }
            $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
            if (-not (Test-Path $framework)) { $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
            $hostFiles = Join-Path $here 'host'
            if (Test-Path $hostFiles) {
                $deployed = Join-Path $env:LOCALAPPDATA 'Unison\Automation\deployed\host'
                New-Item -ItemType Directory -Path $deployed -Force | Out-Null
                Copy-Item "$hostFiles\*" $deployed -Recurse -Force
                Get-ChildItem $deployed -Filter *.exe | ForEach-Object { & "$framework\ngen.exe" install $_.FullName /nologo /silent | Out-Null }
            }
            # Compile now what .NET would compile in the background later, so that PowerShell and other .NET programs
            # start quickly from the first run.
            foreach ($bits in 'Framework64', 'Framework') {
                $ngen = Join-Path $env:WINDIR "Microsoft.NET\$bits\v4.0.30319\ngen.exe"
                if (Test-Path $ngen) { & $ngen executeQueuedItems /nologo /silent | Out-Null }
            }
            if (Test-Path "$here\unison-core.ps1") {
                try { & "$here\unison-core.ps1" } catch { "The strip stopped early: $_" }
            }
            'ready' | Set-Content C:\unison-ready.txt
        } finally {
            Stop-Transcript
            Remove-Item $here -Recurse -Force -ErrorAction SilentlyContinue
            # Windows 7 starts this script from a task, made by a script that holds the password.
            cmd.exe /c "schtasks /delete /tn unison-setup /f >nul 2>&1"
            Remove-Item "$env:WINDIR\Setup\Scripts\SetupComplete.cmd" -Force -ErrorAction SilentlyContinue
            shutdown.exe /s /t 15 /f
        }
        """;

    /// <summary>
    /// The core template's strip, run at first sign-in after the setup above: removes store apps (keeping Notepad,
    /// Terminal, the package installer and the frameworks apps use) and OneDrive, and turns off telemetry, search
    /// indexing, prefetching, maintenance and update tasks, SmartScreen and visual effects. Edge and WebView2 stay, since
    /// apps use them. Steps that fail are logged and skipped.
    /// </summary>
    private const string CoreScript = """
        $ErrorActionPreference = 'Continue'
        # Each step on its own: one that fails (a package Windows refuses to remove) must not stop the others.
        $keep = 'Microsoft.WindowsNotepad', 'Microsoft.WindowsTerminal', 'Microsoft.DesktopAppInstaller', 'Microsoft.VCLibs*', 'Microsoft.UI.Xaml*', 'Microsoft.NET.Native*', 'Microsoft.WindowsAppRuntime*', 'Microsoft.WebView2*', 'Microsoft.MicrosoftEdge*', 'Microsoft.SecHealthUI'
        function Test-Kept([string] $name) { foreach ($pattern in $keep) { if ($name -like $pattern) { return $true } }; return $false }
        foreach ($package in @(Get-AppxProvisionedPackage -Online | Where-Object { -not (Test-Kept $_.DisplayName) })) {
            try { Remove-AppxProvisionedPackage -Online -PackageName $package.PackageName -ErrorAction Stop | Out-Null; "Removed $($package.DisplayName)" }
            catch { "Kept $($package.DisplayName): $($_.Exception.Message.Trim())" }
        }
        foreach ($package in @(Get-AppxPackage -AllUsers | Where-Object { $_.SignatureKind -eq 'Store' -and -not $_.IsFramework -and -not $_.NonRemovable -and -not (Test-Kept $_.Name) })) {
            try { Remove-AppxPackage -Package $package.PackageFullName -AllUsers -ErrorAction Stop }
            catch { "Kept $($package.Name) for the user: $($_.Exception.Message.Trim())" }
        }

        Get-Process OneDrive* -ErrorAction SilentlyContinue | Stop-Process -Force
        foreach ($setup in "$env:WINDIR\System32\OneDriveSetup.exe", "$env:WINDIR\SysWOW64\OneDriveSetup.exe") {
            if (Test-Path $setup) { Start-Process $setup -ArgumentList '/uninstall' -Wait }
        }
        Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name OneDrive*, OneDriveSetup -ErrorAction SilentlyContinue

        $services = 'wuauserv', 'UsoSvc', 'DiagTrack', 'dmwappushservice', 'SysMain', 'WSearch', 'MapsBroker', 'lfsvc', 'XblAuthManager', 'XblGameSave', 'XboxNetApiSvc', 'XboxGipSvc', 'WerSvc', 'PcaSvc', 'RetailDemo', 'wisvc', 'edgeupdate', 'edgeupdatem', 'Fax', 'DoSvc'
        foreach ($name in $services) {
            Stop-Service $name -Force -ErrorAction SilentlyContinue
            Set-Service $name -StartupType Disabled -ErrorAction SilentlyContinue
        }

        $taskPaths = 'Application Experience', 'Customer Experience Improvement Program', 'Defrag', 'Diagnosis', 'DiskDiagnostic', 'Maintenance', 'UpdateOrchestrator', 'WindowsUpdate', 'Windows Defender', 'Feedback\Siuf', 'Windows Error Reporting', 'Maps', 'CloudExperienceHost', 'Flighting\OneSettings', 'Autochk'
        foreach ($path in $taskPaths) {
            Get-ScheduledTask -TaskPath "\Microsoft\Windows\$path\" -ErrorAction SilentlyContinue | Disable-ScheduledTask -ErrorAction SilentlyContinue | Out-Null
        }
        Get-ScheduledTask -TaskName 'MicrosoftEdgeUpdate*' -ErrorAction SilentlyContinue | Disable-ScheduledTask -ErrorAction SilentlyContinue | Out-Null

        function Set-Value([string] $key, [string] $name, [int] $value) {
            New-Item -Path $key -Force -ErrorAction SilentlyContinue | Out-Null
            Set-ItemProperty -Path $key -Name $name -Value $value -Type DWord
        }
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection' AllowTelemetry 0
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\CloudContent' DisableWindowsConsumerFeatures 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System' EnableSmartScreen 0
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search' AllowCortana 0
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' NoAutoUpdate 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' DisableWindowsUpdateAccess 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' DoNotConnectToWindowsUpdateInternetLocations 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' HideFirstRunExperience 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' StartupBoostEnabled 0
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' BackgroundModeEnabled 0
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects' VisualFXSetting 2
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced' TaskbarAnimations 0
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' EnableTransparency 0
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager' SilentInstalledAppsEnabled 0
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager' SystemPaneSuggestionsEnabled 0
        Set-ItemProperty -Path 'HKCU:\Control Panel\Desktop\WindowMetrics' -Name MinAnimate -Value '0'
        powercfg.exe /setactive 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c

        Remove-Item "$env:WINDIR\SoftwareDistribution\Download\*" -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item "$env:TEMP\*" -Recurse -Force -ErrorAction SilentlyContinue
        """;

    /// <summary>
    /// <see cref="CoreScript"/> for Windows 7, which has no offline strip after it: it also turns Defender off, and
    /// leaves out what Windows 7 does not have (store apps, scheduled task commands).
    /// </summary>
    private const string Windows7CoreScript = """
        $ErrorActionPreference = 'Continue'
        # Each step on its own: one that fails (a package Windows refuses to remove) must not stop the others.
        $keep = 'Microsoft.WindowsNotepad', 'Microsoft.WindowsTerminal', 'Microsoft.DesktopAppInstaller', 'Microsoft.VCLibs*', 'Microsoft.UI.Xaml*', 'Microsoft.NET.Native*', 'Microsoft.WindowsAppRuntime*', 'Microsoft.WebView2*', 'Microsoft.MicrosoftEdge*', 'Microsoft.SecHealthUI'
        function Test-Kept([string] $name) { foreach ($pattern in $keep) { if ($name -like $pattern) { return $true } }; return $false }
        if (Get-Command Get-AppxPackage -ErrorAction SilentlyContinue) {
            foreach ($package in @(Get-AppxProvisionedPackage -Online | Where-Object { -not (Test-Kept $_.DisplayName) })) {
                try { Remove-AppxProvisionedPackage -Online -PackageName $package.PackageName -ErrorAction Stop | Out-Null; "Removed $($package.DisplayName)" }
                catch { "Kept $($package.DisplayName): $($_.Exception.Message.Trim())" }
            }
            foreach ($package in @(Get-AppxPackage -AllUsers | Where-Object { $_.SignatureKind -eq 'Store' -and -not $_.IsFramework -and -not $_.NonRemovable -and -not (Test-Kept $_.Name) })) {
                try { Remove-AppxPackage -Package $package.PackageFullName -AllUsers -ErrorAction Stop }
                catch { "Kept $($package.Name) for the user: $($_.Exception.Message.Trim())" }
            }
        }

        Get-Process OneDrive* -ErrorAction SilentlyContinue | Stop-Process -Force
        foreach ($setup in "$env:WINDIR\System32\OneDriveSetup.exe", "$env:WINDIR\SysWOW64\OneDriveSetup.exe") {
            if (Test-Path $setup) { Start-Process $setup -ArgumentList '/uninstall' -Wait }
        }
        Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name OneDrive*, OneDriveSetup -ErrorAction SilentlyContinue

        $services = 'WinDefend', 'wuauserv', 'UsoSvc', 'DiagTrack', 'dmwappushservice', 'SysMain', 'WSearch', 'MapsBroker', 'lfsvc', 'XblAuthManager', 'XblGameSave', 'XboxNetApiSvc', 'XboxGipSvc', 'WerSvc', 'PcaSvc', 'RetailDemo', 'wisvc', 'edgeupdate', 'edgeupdatem', 'Fax', 'DoSvc'
        foreach ($name in $services) {
            Stop-Service $name -Force -ErrorAction SilentlyContinue
            Set-Service $name -StartupType Disabled -ErrorAction SilentlyContinue
        }

        $taskPaths = 'Application Experience', 'Customer Experience Improvement Program', 'Defrag', 'Diagnosis', 'DiskDiagnostic', 'Maintenance', 'UpdateOrchestrator', 'WindowsUpdate', 'Windows Defender', 'Feedback\Siuf', 'Windows Error Reporting', 'Maps', 'CloudExperienceHost', 'Flighting\OneSettings', 'Autochk'
        if (Get-Command Get-ScheduledTask -ErrorAction SilentlyContinue) {
            foreach ($path in $taskPaths) {
                Get-ScheduledTask -TaskPath "\Microsoft\Windows\$path\" -ErrorAction SilentlyContinue | Disable-ScheduledTask -ErrorAction SilentlyContinue | Out-Null
            }
            Get-ScheduledTask -TaskName 'MicrosoftEdgeUpdate*' -ErrorAction SilentlyContinue | Disable-ScheduledTask -ErrorAction SilentlyContinue | Out-Null
        }

        function Set-Value([string] $key, [string] $name, [int] $value) {
            New-Item -Path $key -Force -ErrorAction SilentlyContinue | Out-Null
            Set-ItemProperty -Path $key -Name $name -Value $value -Type DWord
        }
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection' AllowTelemetry 0
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\CloudContent' DisableWindowsConsumerFeatures 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System' EnableSmartScreen 0
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search' AllowCortana 0
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' NoAutoUpdate 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' DisableWindowsUpdateAccess 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' DoNotConnectToWindowsUpdateInternetLocations 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' HideFirstRunExperience 1
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' StartupBoostEnabled 0
        Set-Value 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' BackgroundModeEnabled 0
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects' VisualFXSetting 2
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced' TaskbarAnimations 0
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' EnableTransparency 0
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager' SilentInstalledAppsEnabled 0
        Set-Value 'HKCU:\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager' SystemPaneSuggestionsEnabled 0
        Set-ItemProperty -Path 'HKCU:\Control Panel\Desktop\WindowMetrics' -Name MinAnimate -Value '0'
        powercfg.exe /setactive 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c

        Remove-Item "$env:WINDIR\SoftwareDistribution\Download\*" -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item "$env:TEMP\*" -Recurse -Force -ErrorAction SilentlyContinue
        """;

    /// <summary>Store apps the core template keeps: what apps and Windows' own tools need. Prefixes of package names.</summary>
    private static readonly string[] KeptApps =
    [
        "Microsoft.WindowsNotepad",
        "Microsoft.WindowsTerminal",
        "Microsoft.DesktopAppInstaller",
        "Microsoft.VCLibs",
        "Microsoft.UI.Xaml",
        "Microsoft.NET.Native",
        "Microsoft.WindowsAppRuntime",
        "Microsoft.WebView2",
        "Microsoft.MicrosoftEdge",
    ];

    /// <summary>Windows packages the core template removes, as tiny11's core builder does. Prefixes of package names.</summary>
    private static readonly string[] RemovedPackages =
    [
        "Windows-Defender-Client-Package",
        "Microsoft-Windows-InternetExplorer-Optional-Package",
        "Microsoft-Windows-Kernel-LA57-FoD-Package",
        "Microsoft-Windows-LanguageFeatures-Handwriting-",
        "Microsoft-Windows-LanguageFeatures-OCR-",
        "Microsoft-Windows-LanguageFeatures-Speech-",
        "Microsoft-Windows-LanguageFeatures-TextToSpeech-",
        "Microsoft-Windows-MediaPlayer-Package",
        "Microsoft-Windows-Wallpaper-Content-Extended-FoD-Package",
        "Microsoft-Windows-WordPad-FoD-Package",
        "Microsoft-Windows-TabletPCMath-Package",
        "Microsoft-Windows-StepsRecorder-Package",
    ];

    /// <summary>
    /// Runs in Windows PE instead of Setup's own copy, in one of two ways. On an empty disk it partitions it, writes
    /// Windows to it, makes it start and restarts into it; Windows goes on with the answer file, and on failure the script
    /// shows its log and powers off. On a disk where the setup script has finished (the core template's second start from
    /// the ISO) it strips the offline Windows: Defender's tamper protection cannot stop changes while Windows is not
    /// running, and nothing is installed after them; then it powers off, or shows its log and waits when it failed.
    /// Defender is turned off only here, after the installers: with it off, every Windows Installer package waited
    /// minutes. The Windows PE may be a newer Windows' than the one it writes (Windows 7's cannot apply an image): it
    /// takes the image holding the edition from whichever disc has it.
    /// </summary>
    private static string PeScript(string edition)
    {
        // The virtio disc keeps a driver folder per Windows version: Windows PE loads its own version's, and the
        // installed Windows gets the drivers of its version.
        string drivers = DriverFolder(edition);
        // Windows 7 reads the answers from the disk: it has no driver for the USB controller they are on.
        string copyAnswers =
            drivers == "w7"
                ? """
                    xcopy %ANSWERS%\* W:\unison-setup\ /e /i /q /y >> %LOG% 2>&1
                    if errorlevel 1 (robocopy %ANSWERS%\ W:\unison-setup /e /np /njh /njs >> %LOG% & if errorlevel 8 goto failed)
                    """
                : "";
        const string strip = """
            echo Removing store apps>> %LOG%
            dism /English /Image:%W%\ /Get-ProvisionedAppxPackages > X:\appx.txt
            for /f "tokens=1,2,3" %%a in ('type X:\appx.txt') do if "%%a %%b"=="PackageName :" call :appx %%c
            echo Removing Windows packages>> %LOG%
            dism /English /Image:%W%\ /Get-Packages /Format:Table > X:\packages.txt
            for /f "tokens=1 delims=| " %%p in ('type X:\packages.txt') do call :package %%p
            echo Removing OneDrive>> %LOG%
            takeown /f %W%\Windows\System32\OneDriveSetup.exe >> %LOG%
            icacls %W%\Windows\System32\OneDriveSetup.exe /grant *S-1-5-32-544:F >> %LOG%
            del /f %W%\Windows\System32\OneDriveSetup.exe

            echo Changing the registry>> %LOG%
            reg load HKLM\zSYSTEM %W%\Windows\System32\config\SYSTEM >> %LOG% || goto failed
            reg load HKLM\zSOFTWARE %W%\Windows\System32\config\SOFTWARE >> %LOG% || goto failed
            reg load HKLM\zNTUSER %W%\Users\Default\ntuser.dat >> %LOG% || goto failed
            for %%s in (WinDefend WdNisSvc WdNisDrv WdFilter WdBoot Sense SecurityHealthService wscsvc wuauserv UsoSvc WaaSMedicSvc DiagTrack dmwappushservice SysMain WSearch MapsBroker lfsvc WerSvc PcaSvc DoSvc) do (
                reg query HKLM\zSYSTEM\ControlSet001\Services\%%s > nul 2>&1 && reg add HKLM\zSYSTEM\ControlSet001\Services\%%s /v Start /t REG_DWORD /d 4 /f >> %LOG%
            )
            set P=HKLM\zSOFTWARE\Policies\Microsoft
            reg add "%P%\Windows Defender" /v DisableAntiSpyware /t REG_DWORD /d 1 /f >> %LOG%
            reg add %P%\Windows\System /v EnableSmartScreen /t REG_DWORD /d 0 /f >> %LOG%
            reg add %P%\Windows\WindowsUpdate\AU /v NoAutoUpdate /t REG_DWORD /d 1 /f >> %LOG%
            reg add %P%\Windows\DataCollection /v AllowTelemetry /t REG_DWORD /d 0 /f >> %LOG%
            reg add %P%\Windows\CloudContent /v DisableWindowsConsumerFeatures /t REG_DWORD /d 1 /f >> %LOG%
            reg add %P%\Windows\CloudContent /v DisableCloudOptimizedContent /t REG_DWORD /d 1 /f >> %LOG%
            reg add %P%\Windows\OneDrive /v DisableFileSyncNGSC /t REG_DWORD /d 1 /f >> %LOG%
            reg add %P%\Windows\WindowsCopilot /v TurnOffWindowsCopilot /t REG_DWORD /d 1 /f >> %LOG%
            reg add %P%\Teams /v DisableInstallation /t REG_DWORD /d 1 /f >> %LOG%
            reg add "%P%\Windows\Windows Mail" /v PreventRun /t REG_DWORD /d 1 /f >> %LOG%
            reg add %P%\PushToInstall /v DisablePushToInstall /t REG_DWORD /d 1 /f >> %LOG%
            reg add %P%\Edge /v HideFirstRunExperience /t REG_DWORD /d 1 /f >> %LOG%
            reg add %P%\Edge /v StartupBoostEnabled /t REG_DWORD /d 0 /f >> %LOG%
            reg add %P%\Edge /v BackgroundModeEnabled /t REG_DWORD /d 0 /f >> %LOG%
            reg add HKLM\zSOFTWARE\Microsoft\Windows\CurrentVersion\ReserveManager /v ShippedWithReserves /t REG_DWORD /d 0 /f >> %LOG%
            reg add HKLM\zSYSTEM\ControlSet001\Control\BitLocker /v PreventDeviceEncryption /t REG_DWORD /d 1 /f >> %LOG%
            set C=HKLM\zNTUSER\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager
            for %%v in (ContentDeliveryAllowed OemPreInstalledAppsEnabled PreInstalledAppsEnabled PreInstalledAppsEverEnabled SilentInstalledAppsEnabled SoftLandingEnabled SubscribedContentEnabled SystemPaneSuggestionsEnabled) do (
                reg add %C% /v %%v /t REG_DWORD /d 0 /f >> %LOG%
            )
            reg delete HKLM\zNTUSER\Software\Microsoft\Windows\CurrentVersion\Run /v OneDriveSetup /f >> %LOG% 2>&1
            reg unload HKLM\zNTUSER >> %LOG%
            reg unload HKLM\zSOFTWARE >> %LOG%
            reg unload HKLM\zSYSTEM >> %LOG%

            echo Cleaning the component store>> %LOG%
            dism /English /Image:%W%\ /Cleanup-Image /StartComponentCleanup /ResetBase >> %LOG%
            """;
        return $"""
            @echo off
            set ANSWERS=%~d0
            set LOG=X:\unison-pe.log
            rem With the virtio driver disc in, the disk is a virtio one: Windows PE needs its driver to see it.
            set PE=w10
            for /f "tokens=6 delims=.] " %%b in ('ver') do if %%b GEQ 22000 set PE=w11
            set DRIVERS=
            for %%d in (C D E F G H I J K L M N) do if exist %%d:\viostor\%PE%\amd64\viostor.inf set DRIVERS=%%d:
            if not "%DRIVERS%"=="" drvload %DRIVERS%\viostor\%PE%\amd64\viostor.inf > X:\drvload.txt
            set W=
            for %%d in (C D E F G H I J K L M N) do if exist %%d:\unison-ready.txt set W=%%d:
            if not "%W%"=="" goto strip

            echo Windows PE stage> %LOG%
            rem Setup's Windows PE has no findstr: lines are matched with for /f, which reads DISM's UTF-16 through type.
            set SOURCE=
            for %%d in (C D E F G H I J K L M N) do for %%f in (wim esd) do if exist %%d:\sources\install.%%f (
                dism /English /Get-WimInfo /WimFile:%%d:\sources\install.%%f > X:\images.txt
                for /f "tokens=1,* delims=:" %%a in ('type X:\images.txt') do if /i "%%a"=="Name " (
                    echo %%d:\sources\install.%%f holds%%b>> %LOG%
                    if /i "%%b"==" {edition}" set SOURCE=%%d:\sources\install.%%f
                )
            )
            if "%SOURCE%"=="" (echo No install.wim or install.esd holds {edition}>> %LOG% & goto failed)
            set W=W:
            rem The system disk is the 64 GB one; its number depends on the order drivers found the disks.
            echo list disk > X:\listdisk.txt
            diskpart /s X:\listdisk.txt > X:\disks.txt
            set DISK=
            rem diskpart separates size and unit with a non-breaking space: the size field is compared as text, from
            rem "64" up to "65".
            for /f "tokens=1,2,3,4" %%a in ('type X:\disks.txt') do if "%%a"=="Disk" if "%%c"=="Online" if "%%d" GEQ "64" if "%%d" LSS "65" set DISK=%%b
            if "%DISK%"=="" (type X:\disks.txt>> %LOG% & echo No 64 GB disk found>> %LOG% & goto failed)
            (
            echo select disk %DISK%
            echo clean
            echo create partition primary
            echo format quick fs=ntfs label=Windows
            echo assign letter=W
            echo active
            ) > X:\diskpart.txt
            diskpart /s X:\diskpart.txt >> %LOG% || goto failed
            echo Writing Windows to the disk from %SOURCE%>> %LOG%
            dism /English /Apply-Image /ImageFile:%SOURCE% /Name:"{edition}" /ApplyDir:W:\ >> %LOG% || goto failed
            bcdboot W:\Windows /s W: /f BIOS >> %LOG% || goto failed
            set ARCH=x86
            if exist W:\Windows\SysWOW64 set ARCH=amd64
            if not "%DRIVERS%"=="" (
                echo Adding the virtio drivers>> %LOG%
                dism /English /Image:W:\ /Add-Driver /Driver:%DRIVERS%\viostor\{drivers}\%ARCH% >> %LOG% || goto failed
                dism /English /Image:W:\ /Add-Driver /Driver:%DRIVERS%\NetKVM\{drivers}\%ARCH% >> %LOG% || goto failed
            )
            if exist %ANSWERS%\install for /f "delims=" %%u in ('dir /b /on %ANSWERS%\install\*.msu %ANSWERS%\install\*.cab 2^>nul') do (
                echo Adding %%u>> %LOG%
                dism /English /Image:W:\ /Add-Package /PackagePath:%ANSWERS%\install\%%u >> %LOG% || goto failed
            )
            {copyAnswers}
            if exist %ANSWERS%\SetupComplete.cmd (
                mkdir W:\Windows\Setup\Scripts
                copy /y %ANSWERS%\SetupComplete.cmd W:\Windows\Setup\Scripts\SetupComplete.cmd >> %LOG% || goto failed
            )
            mkdir W:\Windows\Panther
            copy /y %ANSWERS%\autounattend.xml W:\Windows\Panther\unattend.xml >> %LOG% || goto failed
            echo Done>> %LOG%
            copy /y %LOG% W:\unison-pe.log > nul
            wpeutil reboot
            exit /b 0

            :failed
            echo FAILED>> %LOG%
            cls
            type %LOG%
            rem ping waits only once the network stack runs, which Setup's Windows PE leaves off.
            wpeutil InitializeNetwork > nul
            if "%MODE%"=="strip" goto hang
            ping -n 90 127.0.0.1 > nul
            wpeutil shutdown
            exit /b 1
            :hang
            ping -n 600 127.0.0.1 > nul
            goto hang

            :strip
            set MODE=strip
            echo Stripping the installed Windows on %W%> %LOG%
            {strip}
            echo Done>> %LOG%
            copy /y %LOG% %W%\unison-strip.log > nul
            wpeutil shutdown
            exit /b 0

            rem Setup's Windows PE has no findstr: package names are compared with each prefix as a substring.
            :appx
            set N=%~1
            {Matches(KeptApps, "exit /b")}
            dism /English /Image:%W%\ /Remove-ProvisionedAppxPackage /PackageName:%N% >> %LOG%
            exit /b

            :package
            set N=%~1
            {Matches(RemovedPackages, "goto remove-package")}
            exit /b
            :remove-package
            dism /English /Image:%W%\ /Remove-Package /PackageName:%N% /NoRestart >> %LOG%
            exit /b
            """;
    }

    /// <summary>Batch lines that run <paramref name="then"/> when N starts with one of the prefixes, ignoring case.</summary>
    private static string Matches(IEnumerable<string> prefixes, string then) =>
        string.Join("\n", prefixes.Select(prefix => $"if /i \"%N:~0,{prefix.Length}%\"==\"{prefix}\" {then}"));

    /// <summary>The virtio disc's driver folder for a Windows edition.</summary>
    private static string DriverFolder(string edition) =>
        edition.StartsWith("Windows 7", StringComparison.Ordinal) ? "w7"
        : edition.StartsWith("Windows 10", StringComparison.Ordinal) ? "w10"
        : "w11";

    /// <summary>
    /// The key Windows installs with, which keeps its OOBE from asking for one: Microsoft's generic key for Windows 10
    /// and 11 Pro, and its public KMS client keys for Windows 7's business editions. Windows stays unactivated.
    /// </summary>
    private static string ProductKey(string edition) =>
        edition.ToUpperInvariant() switch
        {
            "WINDOWS 7 PROFESSIONAL" => "FJ82H-XT6CR-J8D7P-XQJJ2-GPDD4",
            "WINDOWS 7 ENTERPRISE" => "33PXH-7Y6KF-2VJC9-XBBR8-HVTHH",
            _ when edition.StartsWith("Windows 7", StringComparison.OrdinalIgnoreCase) => throw new ArgumentException(
                $"{edition} needs a product key at setup: build Windows 7 PROFESSIONAL or ENTERPRISE."
            ),
            _ => "VK7JG-NPHTM-C97JM-9MPGT-3V66T",
        };

    /// <summary>Windows 7's setup script, which the PE stage copies to the disk.</summary>
    private const string SetupCommand = @"powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\unison-setup\unison-setup.ps1";

    /// <summary>
    /// Windows 7's way to the setup script: Windows Setup runs this as SYSTEM once its OOBE is done, and it makes a task
    /// that starts the script, elevated, when the user signs in. The script deletes the task and this file.
    /// </summary>
    private static string SetupCompleteScript(string password) =>
        $"""
            @echo off
            schtasks /create /tn unison-setup /tr "{SetupCommand}" /sc onlogon /ru {User} /rp {password} /rl highest /it /f > C:\unison-setupcomplete.log 2>&1
            """;

    private static string AnswerFile(string edition, string password)
    {
        string user = SecurityElement.Escape(User);
        string secret = SecurityElement.Escape(password);
        bool seven = edition.StartsWith("Windows 7", StringComparison.Ordinal);
        string Component(string name, string architecture = "amd64") =>
            $"""<component name="{name}" processorArchitecture="{architecture}" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">""";
        // Windows 7 rejects settings it does not know, and its 32-bit edition reads the x86 components, so each is
        // written for both. Skipping its OOBE would also skip the first sign-in commands.
        string oobe = seven
            ? """
                  <OOBE>
                    <HideEULAPage>true</HideEULAPage>
                    <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
                    <NetworkLocation>Work</NetworkLocation>
                    <ProtectYourPC>3</ProtectYourPC>
                  </OOBE>
                """
            : """
                  <OOBE>
                    <HideEULAPage>true</HideEULAPage>
                    <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>
                    <HideOnlineAccountScreens>true</HideOnlineAccountScreens>
                    <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
                    <ProtectYourPC>3</ProtectYourPC>
                  </OOBE>
                """;
        string productKey = $"<ProductKey>{ProductKey(edition)}</ProductKey>";
        // Windows 7 records first sign-in commands but never starts them (nor RunOnce entries) at its first sign-in:
        // its setup script is started by a task instead (see SetupCompleteScript).
        string firstLogon = seven
            ? ""
            : $"""
                  <FirstLogonCommands>
                    <SynchronousCommand wcm:action="add">
                      <Order>1</Order>
                      <CommandLine>cmd.exe /c for %d in (D E F G H I J K) do if exist %d:\unison-setup.ps1 powershell.exe -NoProfile -ExecutionPolicy Bypass -File %d:\unison-setup.ps1</CommandLine>
                      <RequiresUserInput>false</RequiresUserInput>
                    </SynchronousCommand>
                  </FirstLogonCommands>
                """;
        string Installed(string architecture) =>
            $"""
                  <settings pass="specialize">
                    {Component("Microsoft-Windows-Shell-Setup", architecture)}
                      <ComputerName>Unison-VM</ComputerName>
                      <TimeZone>UTC</TimeZone>
                      {productKey}
                    </component>
                    {Component("Microsoft-Windows-Deployment", architecture)}
                      <RunSynchronous>
                        <RunSynchronousCommand wcm:action="add"><Order>1</Order><Path>reg.exe add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>
                      </RunSynchronous>
                    </component>
                  </settings>
                  <settings pass="oobeSystem">
                    {Component("Microsoft-Windows-International-Core", architecture)}
                      <InputLocale>en-US</InputLocale><SystemLocale>en-US</SystemLocale><UILanguage>en-US</UILanguage><UserLocale>en-US</UserLocale>
                    </component>
                    {Component("Microsoft-Windows-Shell-Setup", architecture)}
                      {oobe}
                      <UserAccounts>
                        <LocalAccounts>
                          <LocalAccount wcm:action="add">
                            <Name>{user}</Name><Group>Administrators</Group>
                            <Password><Value>{secret}</Value><PlainText>true</PlainText></Password>
                          </LocalAccount>
                        </LocalAccounts>
                      </UserAccounts>
                      <AutoLogon>
                        <Enabled>true</Enabled><Username>{user}</Username><LogonCount>9999999</LogonCount>
                        <Password><Value>{secret}</Value><PlainText>true</PlainText></Password>
                      </AutoLogon>
                      {firstLogon}
                    </component>
                  </settings>
                """;
        // Windows Setup only starts the Windows PE stage script, which writes Windows to the disk and restarts into it;
        // the passes after that come from this file, copied into the installed Windows.
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
              <settings pass="windowsPE">
                {Component("Microsoft-Windows-International-Core-WinPE")}
                  <SetupUILanguage><UILanguage>en-US</UILanguage></SetupUILanguage>
                  <InputLocale>en-US</InputLocale><SystemLocale>en-US</SystemLocale><UILanguage>en-US</UILanguage><UserLocale>en-US</UserLocale>
                </component>
                {Component("Microsoft-Windows-Setup")}
                  <RunSynchronous>
                    <RunSynchronousCommand wcm:action="add"><Order>1</Order><Path>cmd.exe /c for %d in (C D E F G H I J K L M N) do if exist %d:\unison-pe.cmd call %d:\unison-pe.cmd</Path></RunSynchronousCommand>
                  </RunSynchronous>
                  <UserData><AcceptEula>true</AcceptEula></UserData>
                </component>
              </settings>
            {Installed("amd64")}
            {(seven ? Installed("x86") : "")}
            </unattend>
            """;
    }
}
