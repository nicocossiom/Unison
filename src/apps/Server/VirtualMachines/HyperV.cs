using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// The PowerShell scripts that drive Hyper-V through its PowerShell module, and how they are run. Every script is built
/// from plain values, so what it does can be read without Hyper-V.
/// </summary>
public static class HyperV
{
    /// <summary>The checkpoint each machine is restored to: its user's desktop, signed in.</summary>
    public const string Checkpoint = "desktop";

    /// <summary>The switch machines join when the pool names none: Hyper-V's own, with NAT and DHCP.</summary>
    public const string DefaultSwitch = "Default Switch";

    /// <summary>The well-known SID of the local group Hyper-V Administrators, whatever the system's language calls it.</summary>
    public const string AdministratorsGroup = "S-1-5-32-578";

    /// <summary>
    /// Why Hyper-V cannot be used, or null when it can: whether its management service and its PowerShell module are
    /// there, and whether the server's user may use it.
    /// </summary>
    /// <param name="service">The state of the Virtual Machine Management service (<c>vmms</c>), or <c>Missing</c>.</param>
    /// <param name="module">The Hyper-V PowerShell module is installed.</param>
    /// <param name="allowed">The user is in Hyper-V Administrators, or an administrator running elevated.</param>
    /// <param name="user">The server's user, as Windows names it.</param>
    public static string? Problem(string service, bool module, bool allowed, string user)
    {
        if (string.Equals(service, "Missing", StringComparison.OrdinalIgnoreCase) || !module)
            return "Hyper-V is off on the server's computer: turn on the Windows feature Hyper-V (with its PowerShell module), "
                + $"restart, and add {user} to Hyper-V Administrators.";
        if (!string.Equals(service, "Running", StringComparison.OrdinalIgnoreCase))
            return $"Hyper-V's Virtual Machine Management service (vmms) is {service.ToLowerInvariant()}: start it, or restart the computer.";
        if (!allowed)
            return $"{user} is not in Hyper-V Administrators, so Hyper-V refuses it: an administrator adds it "
                + $"(Add-LocalGroupMember -SID {AdministratorsGroup} -Member '{user}'), then {user} signs in again.";
        return null;
    }

    /// <summary>
    /// Checks that Hyper-V can be used by the server's user, throwing with what is missing: Hyper-V turned on, its
    /// service running, the user in Hyper-V Administrators.
    /// </summary>
    public static async Task CheckAsync(string? folder, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Hyper-V runs on Windows only; use the qemu provider elsewhere.");
        System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        System.Security.Principal.WindowsPrincipal principal = new(identity);
        bool allowed =
            principal.IsInRole(new System.Security.Principal.SecurityIdentifier(AdministratorsGroup))
            || principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        string[] found = (await RunAsync(folder, PresenceScript, cancellation).ConfigureAwait(false)).Trim().Split('|');
        string? problem = Problem(found[0], found.Length > 1 && bool.Parse(found[1]), allowed, identity.Name);
        if (problem is not null)
            throw new InvalidOperationException(problem);
    }

    /// <summary>Says the state of Hyper-V's management service and whether its module is installed: <c>state|module</c>.</summary>
    public const string PresenceScript = """
        $service = Get-Service -Name vmms -ErrorAction SilentlyContinue
        $module = [bool](Get-Module -ListAvailable -Name Hyper-V)
        "$(if ($service) { $service.Status } else { 'Missing' })|$module"
        """;

    /// <summary>
    /// The name of a pool's machine in Hyper-V: the pool, a short hash of the server's work folder (so that two servers
    /// on one computer never share machines) and its number.
    /// </summary>
    public static string MachineName(string pool, string workFolder, int index)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(workFolder).ToLowerInvariant()));
        return $"unison-{pool}-{Convert.ToHexString(hash)[..6].ToLowerInvariant()}-{index}";
    }

    /// <summary>
    /// What a machine's checkpoint was taken from, kept in its notes: the template's disk, its memory and processors, its
    /// switch and the address of the switch on the server's side. A checkpoint taken from anything else is not resumed:
    /// a restored machine keeps the network address it had, which a switch given a new subnet would not reach.
    /// </summary>
    public static string Notes(DateTime diskWritten, int memoryMb, int cpus, string switchName, string switchAddress) =>
        string.Create(CultureInfo.InvariantCulture, $"unison {diskWritten.Ticks:x} {memoryMb} {cpus} {switchName} {switchAddress}");

    /// <summary>A text as a PowerShell literal: in single quotes, which are doubled inside.</summary>
    public static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Says, as one line of JSON, whether a machine exists, its notes, whether it has its checkpoint, and the server's
    /// address on its switch (empty when the server has none there). Fails when the switch does not exist.
    /// </summary>
    public static string StateScript(string name, string switchName) =>
        $$"""
            if (-not (Get-VMSwitch -Name {{Quote(switchName)}} -ErrorAction SilentlyContinue)) { throw {{Quote(
                $"Hyper-V has no virtual switch named \"{switchName}\"."
            )}} }
            $vm = Get-VM -Name {{Quote(name)}} -ErrorAction SilentlyContinue
            $checkpoint = if ($vm) { [bool](Get-VMSnapshot -VM $vm -Name {{Quote(Checkpoint)}} -ErrorAction SilentlyContinue) } else { $false }
            $address = Get-NetIPAddress -InterfaceAlias {{Quote($"vEthernet ({switchName})")}} -AddressFamily IPv4 -ErrorAction SilentlyContinue | Select-Object -First 1
            [pscustomobject]@{ Exists = [bool]$vm; Notes = "$(if ($vm) { $vm.Notes })"; Checkpoint = $checkpoint; SwitchAddress = "$($address.IPAddress)" } | ConvertTo-Json -Compress
            """;

    /// <summary>
    /// Makes a machine and starts it: a Generation 1 machine (the template boots from BIOS) on a differencing VHDX over
    /// the template's disk, with fixed memory, on the switch given, its files and checkpoints in its own folder.
    /// </summary>
    public static string CreateScript(string name, string folder, string parentDisk, int memoryMb, int cpus, string switchName) =>
        $"""
            $disk = Join-Path {Quote(folder)} 'disk.vhdx'
            New-VHD -Path $disk -ParentPath {Quote(parentDisk)} -Differencing | Out-Null
            $vm = New-VM -Name {Quote(name)} -Generation 1 -MemoryStartupBytes {memoryMb.ToString(CultureInfo.InvariantCulture)}MB -VHDPath $disk -SwitchName {Quote(
                switchName
            )} -Path {Quote(folder)}
            Set-VM -VM $vm -ProcessorCount {cpus.ToString(CultureInfo.InvariantCulture)} -StaticMemory -CheckpointType Standard -AutomaticCheckpointsEnabled $false -AutomaticStartAction Nothing -AutomaticStopAction TurnOff -SnapshotFileLocation {Quote(
                folder
            )} -SmartPagingFilePath {Quote(folder)} -Notes ''
            Start-VM -VM $vm
            """;

    /// <summary>
    /// Waits until a running machine reports its IPv4 address to Hyper-V (through its integration services), and says
    /// it; fails when it stops or reports none in time.
    /// </summary>
    public static string AddressScript(string name, TimeSpan limit) =>
        $"""
            $until = (Get-Date).AddSeconds({limit.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)})
            while ((Get-Date) -lt $until) {"{"}
                $vm = Get-VM -Name {Quote(name)}
                if ($vm.State -ne 'Running') {"{"} throw "{name} stopped: it is $($vm.State)." {"}"}
                $address = (Get-VMNetworkAdapter -VM $vm).IPAddresses | Where-Object {"{"} $_ -match '^\d+\.\d+\.\d+\.\d+$' -and $_ -notlike '169.254.*' {"}"} | Select-Object -First 1
                if ($address) {"{"} $address; exit 0 {"}"}
                Start-Sleep -Milliseconds 500
            {"}"}
            throw "{name} told Hyper-V no address in {limit.TotalMinutes.ToString(
                "0",
                CultureInfo.InvariantCulture
            )} minutes: its Hyper-V integration services did not start, or its switch gave it none."
            """;

    /// <summary>Checkpoints a running machine with its memory, and notes what it was taken from.</summary>
    public static string CheckpointScript(string name, string notes) =>
        $"""
            Checkpoint-VM -Name {Quote(name)} -SnapshotName {Quote(Checkpoint)}
            Set-VM -Name {Quote(name)} -Notes {Quote(notes)}
            """;

    /// <summary>
    /// Turns a machine off, if it runs, and restores its checkpoint, throwing away everything it changed since; it is
    /// left saved, so that starting it resumes its desktop.
    /// </summary>
    public static string ResetScript(string name) =>
        $"""
            $vm = Get-VM -Name {Quote(name)}
            if ($vm.State -ne 'Off' -and $vm.State -ne 'Saved') {"{"} Stop-VM -VM $vm -TurnOff -Force {"}"}
            Restore-VMSnapshot -VMName {Quote(name)} -Name {Quote(Checkpoint)} -Confirm:$false
            """;

    /// <summary>Restores a machine's checkpoint and starts it: it resumes on its user's desktop.</summary>
    public static string ResumeScript(string name) => ResetScript(name) + "\n" + $"Start-VM -Name {Quote(name)}";

    /// <summary>Turns a machine off and removes it with its checkpoints; its files are deleted afterwards.</summary>
    public static string RemoveScript(string name) =>
        $"""
            $vm = Get-VM -Name {Quote(name)} -ErrorAction SilentlyContinue
            if ($vm) {"{"}
                if ($vm.State -ne 'Off') {"{"} Stop-VM -VM $vm -TurnOff -Force {"}"}
                Remove-VM -VM $vm -Force
            {"}"}
            """;

    /// <summary>
    /// Saves a running machine's screen as a PNG: Hyper-V's picture of its display at the display's own size, in
    /// RGB565, written out with System.Drawing.
    /// </summary>
    public static string ScreenshotScript(string name, string path) =>
        $$"""
            Add-Type -AssemblyName System.Drawing
            $vm = Get-VM -Name {{Quote(name)}}
            $namespace = 'root\virtualization\v2'
            $service = Get-CimInstance -Namespace $namespace -ClassName Msvm_VirtualSystemManagementService
            $settings = Get-CimInstance -Namespace $namespace -ClassName Msvm_VirtualSystemSettingData -Filter "InstanceID='Microsoft:$($vm.Id)'"
            $head = Get-CimInstance -Namespace $namespace -ClassName Msvm_VideoHead | Where-Object { $_.SystemName -eq "$($vm.Id)" } | Select-Object -First 1
            $width = if ($head -and $head.CurrentHorizontalResolution) { [int]$head.CurrentHorizontalResolution } else { 1024 }
            $height = if ($head -and $head.CurrentVerticalResolution) { [int]$head.CurrentVerticalResolution } else { 768 }
            $picture = Invoke-CimMethod -InputObject $service -MethodName GetVirtualSystemThumbnailImage -Arguments @{ TargetSystem = $settings; WidthPixels = [uint16]$width; HeightPixels = [uint16]$height }
            if ($picture.ReturnValue -ne 0 -or -not $picture.ImageData) { throw "Hyper-V gave no picture of {{name}} ($($picture.ReturnValue))." }
            $bitmap = New-Object System.Drawing.Bitmap $width, $height, ([System.Drawing.Imaging.PixelFormat]::Format16bppRgb565)
            $data = $bitmap.LockBits((New-Object System.Drawing.Rectangle 0, 0, $width, $height), [System.Drawing.Imaging.ImageLockMode]::WriteOnly, $bitmap.PixelFormat)
            for ($row = 0; $row -lt $height; $row++) {
                [System.Runtime.InteropServices.Marshal]::Copy([byte[]]$picture.ImageData, $row * $width * 2, [IntPtr]($data.Scan0.ToInt64() + $row * $data.Stride), $width * 2)
            }
            $bitmap.UnlockBits($data)
            $bitmap.Save({{Quote(path)}}, [System.Drawing.Imaging.ImageFormat]::Png)
            $bitmap.Dispose()
            """;

    /// <summary>
    /// The script as it is run: errors stop it, progress is not shown, and a failure ends it with its message alone on
    /// the error output and exit code 1.
    /// </summary>
    public static string Wrap(string script) =>
        "$ErrorActionPreference = 'Stop'\n$ProgressPreference = 'SilentlyContinue'\ntry {\n"
        + script
        + "\n} catch {\n    [Console]::Error.WriteLine($_.Exception.Message)\n    exit 1\n}";

    /// <summary>
    /// PowerShell's arguments to run a script: no profile, no prompts, the script encoded so that nothing in it needs
    /// quoting on the command line.
    /// </summary>
    public static string[] Arguments(string script) =>
        [
            "-NoLogo",
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(Wrap(script))),
        ];

    /// <summary>
    /// PowerShell: <c>pwsh.exe</c> or <c>powershell.exe</c> in the folder given, otherwise the Windows PowerShell every
    /// Windows has.
    /// </summary>
    public static string PowerShell(string? folder)
    {
        if (folder is not null)
        {
            foreach (string file in new[] { "pwsh.exe", "powershell.exe" })
            {
                string path = Path.Combine(folder, file);
                if (File.Exists(path))
                    return path;
            }
            throw new FileNotFoundException($"Neither pwsh.exe nor powershell.exe is in {folder}.");
        }
        return Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    /// <summary>
    /// What Hyper-V said when it failed, as the error to show: its refusal for lack of rights becomes what to do about
    /// it.
    /// </summary>
    public static string Failure(string message)
    {
        string said = message.Trim();
        return said.Contains("required permission", StringComparison.OrdinalIgnoreCase)
            ? $"Hyper-V refused the server's user: add it to Hyper-V Administrators (SID {AdministratorsGroup}), then sign in again. Hyper-V said: {said}"
            : $"Hyper-V failed: {said}";
    }

    /// <summary>qemu-img's arguments to convert a template's disk to a dynamic VHDX.</summary>
    public static string[] ConvertArguments(string disk, string vhdx) => ["convert", "-O", "vhdx", "-o", "subformat=dynamic", disk, vhdx];

    /// <summary>
    /// Gives a template a disk for Hyper-V, once: its QEMU disk converted to VHDX beside it, with the same name, and named
    /// in <c>vm.json</c>. qemu-img writes a sparse file, which Hyper-V refuses to attach, so the file is made an ordinary
    /// one. The conversion goes to a temporary name first, so a half-written disk is never named. The template must not
    /// be in use while it is converted.
    /// </summary>
    /// <param name="templateFolder">The template's folder.</param>
    /// <param name="qemuFolder">The folder of QEMU's programs, when they are not on the path.</param>
    /// <param name="cancellation">Stops it; the template is left as it was.</param>
    public static async Task<string> ConvertTemplateAsync(
        string templateFolder,
        string? qemuFolder,
        CancellationToken cancellation = default
    )
    {
        templateFolder = Path.GetFullPath(templateFolder);
        VmTemplate template = VmTemplate.Load(templateFolder);
        string name = Path.ChangeExtension(template.Disk, ".vhdx");
        string vhdx = Path.Combine(templateFolder, name);
        string partial = vhdx + ".converting";
        File.Delete(partial);
        try
        {
            await Qemu.RunAsync(
                    Qemu.Program(qemuFolder, "qemu-img"),
                    ConvertArguments(Path.Combine(templateFolder, template.Disk), partial),
                    cancellation
                )
                .ConfigureAwait(false);
            await Qemu.RunAsync("fsutil", ["sparse", "setflag", partial, "0"], cancellation).ConfigureAwait(false);
            File.Move(partial, vhdx, true);
        }
        finally
        {
            File.Delete(partial);
        }
        await File.WriteAllTextAsync(
                Path.Combine(templateFolder, VmTemplate.FileName),
                System.Text.Json.JsonSerializer.Serialize(template with { HyperVDisk = name }, ServerJson.Default.VmTemplate),
                cancellation
            )
            .ConfigureAwait(false);
        return vhdx;
    }

    /// <summary>Runs a script in PowerShell to the end; what it printed, or an error with what Hyper-V said.</summary>
    public static async Task<string> RunAsync(string? folder, string script, CancellationToken cancellation)
    {
        ProcessStartInfo start = new(PowerShell(folder))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in Arguments(script))
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("PowerShell did not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellation);
        Task<string> errors = process.StandardError.ReadToEndAsync(cancellation);
        try
        {
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new IOException(Failure(await errors.ConfigureAwait(false)));
        return await output.ConfigureAwait(false);
    }
}
