using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Server;

/// <summary>What a computer says when it is checked over SSH.</summary>
/// <param name="Computer">Its name.</param>
/// <param name="User">The SSH user.</param>
/// <param name="Os">Windows' version.</param>
/// <param name="SignedIn">Whether that user has a desktop session.</param>
/// <param name="Locked">Whether the desktop is locked or at the sign-in screen.</param>
/// <param name="FreeGb">Free space on the system drive.</param>
public sealed record ComputerCheck(string Computer, string User, string Os, bool SignedIn, bool Locked, long FreeGb);

/// <summary>An app to copy to a computer and list in its host's catalogue.</summary>
/// <param name="Name">Its name in the catalogue.</param>
/// <param name="Folder">The local folder holding it.</param>
/// <param name="Executable">Its executable, relative to the folder.</param>
/// <param name="Arguments">Its usual arguments.</param>
public sealed record AppDeployment(string Name, string Folder, string Executable, IReadOnlyList<string> Arguments);

/// <summary>A computer made ready: how to connect to its host, or why it is not ready.</summary>
/// <param name="Target">Its SSH name.</param>
/// <param name="Address">The address of its host.</param>
/// <param name="Key">The key of this session.</param>
/// <param name="Fingerprint">The certificate of its host, read over SSH.</param>
/// <param name="PortOpen">Whether the host's port answers directly from here.</param>
/// <param name="Problem">What stands in the way; null when nothing does.</param>
/// <param name="Installed">Whether its host is one installed on it, used as it is, rather than one copied for the run.</param>
public sealed record PreparedComputer(
    string Target,
    string Address,
    string Key,
    string Fingerprint,
    bool PortOpen,
    string? Problem,
    bool Installed = false
);

/// <summary>
/// Prepares a computer over SSH with the system's OpenSSH client, so that its keys, configuration and known hosts apply:
/// checks it, copies what changed, starts the host in the signed-in desktop, and removes it all afterwards. SSH is only
/// for this: drivers then connect to the host directly. A Windows before 10 (Windows 7), whose PowerShell is 2.0, gets
/// scripts of its own. A computer whose installed host answers with the key is used through that host as it is: only
/// the run's apps are copied, and listed for it in <c>deployed\apps.json</c>.
/// </summary>
public sealed class ComputerSetup(string target)
{
    private const string Root = @"$env:LOCALAPPDATA\Unison\Automation\deployed";
    private const string AvaloniaExecutable = "Unison.Host.Avalonia.exe";

    internal static string PreferredHostFolder(string folder)
    {
        string modern = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) ?? "", "host-avalonia");
        return File.Exists(Path.Combine(modern, AvaloniaExecutable)) ? modern : folder;
    }

    private const string HostExecutable = "Unison.Host.exe";

    /// <summary>
    /// Sets <c>$osName</c> to the Windows as MachineMonitor.System names it, from the registry; also valid in Windows
    /// PowerShell 2.0.
    /// </summary>
    private const string OsNameScript = """
        $nt = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
        $osName = [string]$nt.ProductName
        $osBuild = [int]$nt.CurrentBuildNumber
        if ($osBuild -ge 22000 -and $osName.StartsWith('Windows 10')) { $osName = 'Windows 11' + $osName.Substring(10) }
        if ($nt.CSDVersion) { $osName += ' ' + ([string]$nt.CSDVersion).Replace('Service Pack ', 'SP') }
        $osRelease = $nt.ReleaseId
        if ($nt.DisplayVersion) { $osRelease = $nt.DisplayVersion }
        if ($osRelease) { $osName += ' ' + $osRelease }
        $osName += ' (build ' + $osBuild
        if ($nt.UBR -ne $null) { $osName += '.' + $nt.UBR }
        $osName += '), '
        if ([IntPtr]::Size -eq 8 -or $env:PROCESSOR_ARCHITEW6432) { $osName += '64-bit' } else { $osName += '32-bit' }
        """;
    private static readonly string[] SshOptions =
    [
        "-o",
        "BatchMode=yes",
        "-o",
        "ConnectTimeout=10",
        "-o",
        "StrictHostKeyChecking=accept-new",
    ];

    /// <summary>How to reach it over SSH when its name alone does not say it, as for a virtual machine; null otherwise.</summary>
    public VirtualMachines.SshEndpoint? Endpoint { get; init; }

    /// <summary>The address its host is reached at, port included, when it is not the SSH address and the host's port.</summary>
    public string? HostAddress { get; init; }

    /// <summary>The setup of a lab computer: by its SSH name alone, or with the address, user, port and key given.</summary>
    public static ComputerSetup Of(Client.LabComputer computer) =>
        computer is { Address: null or "", User: null or "", Port: null, KeyFile: null or "" }
            ? new ComputerSetup(computer.Name)
            : new ComputerSetup(computer.Name)
            {
                Endpoint = new VirtualMachines.SshEndpoint(
                    computer.Address is { Length: > 0 } address ? address : computer.Name,
                    computer.Port,
                    computer.User is { Length: > 0 } user ? user : null,
                    computer.KeyFile is { Length: > 0 } key ? key : null,
                    null
                ),
            };

    private string Destination =>
        Endpoint is { } endpoint ? (endpoint.User is { } user ? $"{user}@{endpoint.Address}" : endpoint.Address) : Target;

    private string[] Options(bool copying)
    {
        // Copies are compressed: apps published self-contained shrink to about a third, which matters on slow links.
        List<string> options = [.. SshOptions, .. copying ? new[] { "-C" } : []];
        if (Endpoint is not { } endpoint)
            return [.. options];
        if (endpoint.Port is { } port)
            options.AddRange([copying ? "-P" : "-p", port.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (endpoint.IdentityFile is { } identity)
            options.AddRange(["-i", identity, "-o", "IdentitiesOnly=yes"]);
        if (endpoint.KnownHostsFile is { } knownHosts)
            options.AddRange(["-o", "UserKnownHostsFile=" + knownHosts]);
        return [.. options];
    }

    /// <summary>Runs the whole script given on standard input as one block, whichever shell SSH starts it from.</summary>
    private static readonly string ReadScript = Convert.ToBase64String(
        Encoding.Unicode.GetBytes("& ([scriptblock]::Create([Console]::In.ReadToEnd()))")
    );

    /// <summary>The computer's SSH name: an alias of the SSH configuration, or <c>user@address</c>.</summary>
    public string Target { get; } = target;

    /// <summary>What one trip over SSH learned: the computer, whether its Windows is before 10, where the deployed folder is, and the hashes of the files it holds, by path from that folder.</summary>
    private sealed record Inspection(ComputerCheck Check, bool BeforeWindows10, bool WindowsX64, string RootFolder, Dictionary<string, string> Files);

    /// <summary>What was sent to the computer and is left for its next script to apply: the archive to unpack, and the files to remove.</summary>
    private sealed record Delivery(string? Archive, IReadOnlyList<string> Extra, int Changed);

    /// <summary>
    /// The script that reads what the computer is and, for the given folders of the deployed folder, the hashes of their
    /// files; with <paramref name="stopHost"/>, it also stops a host left running there, unless nobody is signed in.
    /// It runs on every Windows PowerShell, 2.0 included, and prints one line of JSON, then <c>ROOT</c> and the hashes.
    /// </summary>
    private static string InspectScript(IReadOnlyList<string> folders, bool stopHost)
    {
        string check =
            OsNameScript
            + $$"""

                $root = "{{Root}}"
                $me = $env:USERNAME
                $signedIn = $false
                foreach ($shell in @(Get-WmiObject Win32_Process -Filter "Name='explorer.exe'")) {
                    if ($shell.GetOwner().User -eq $me) { $signedIn = $true }
                }
                $locked = [bool](Get-Process LogonUI -ErrorAction SilentlyContinue)
                $free = [math]::Floor((New-Object IO.DriveInfo 'C').AvailableFreeSpace / 1GB)
                $before10 = $osBuild -lt 10240
                $x64 = $env:PROCESSOR_ARCHITECTURE -eq 'AMD64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'AMD64'
                function Text([string] $value) { '"' + $value.Trim().Replace('\', '\\').Replace('"', '\"') + '"' }
                # Windows PowerShell 2.0 wraps its own output at 80 columns.
                [Console]::Out.WriteLine('{"computer":' + (Text $env:COMPUTERNAME) + ',"user":' + (Text $me) + ',"os":' + (Text $osName) + ',"signedIn":' + "$signedIn".ToLowerInvariant() + ',"locked":' + "$locked".ToLowerInvariant() + ',"freeGb":' + $free + ',"windowsX64":' + "$x64".ToLowerInvariant() + ',"beforeWindows10":' + "$before10".ToLowerInvariant() + '}')
                """;
        string stop = $$"""
            if (-not $signedIn) { return }
            Get-Process Unison.Host,Unison.Host.Avalonia -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$root\*" } | Stop-Process -Force
            Start-Sleep -Milliseconds 500
            """;
        string list = $$"""
            New-Item -ItemType Directory -Force $root | Out-Null
            $full = (Resolve-Path $root).Path.TrimEnd('\')
            [Console]::Out.WriteLine('ROOT ' + $full)
            $sha = [Security.Cryptography.SHA256]::Create()
            foreach ($name in @({{string.Join(",", folders.Select(Quote))}})) {
                New-Item -ItemType Directory -Force "$full\$name" | Out-Null
                Get-ChildItem "$full\$name" -Recurse | Where-Object { -not $_.PSIsContainer } | ForEach-Object {
                    $stream = [IO.File]::OpenRead($_.FullName)
                    try { $hash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') } finally { $stream.Close() }
                    [Console]::Out.WriteLine($hash + ' ' + $_.FullName.Substring($full.Length + 1))
                }
            }
            """;
        List<string> parts = [check];
        if (stopHost)
            parts.Add(stop);
        if (folders.Count > 0)
            parts.Add(list);
        return string.Join("\n", parts);
    }

    /// <summary>Runs <see cref="InspectScript"/>: one trip for what the check, the stopping of the old host and the listing of its files would each ask for.</summary>
    private async Task<Inspection> InspectAsync(IReadOnlyList<string> folders, bool stopHost, CancellationToken cancellation)
    {
        string said = await RunAsync(InspectScript(folders, stopHost), cancellation).ConfigureAwait(false);
        string? json = null;
        string root = "";
        Dictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);
        foreach (string line in said.Split('\n'))
        {
            string entry = line.Trim();
            int space = entry.IndexOf(' ');
            if (entry.StartsWith('{'))
                json = entry;
            else if (entry.StartsWith("ROOT ", StringComparison.Ordinal))
                root = entry["ROOT ".Length..];
            else if (space == 64)
                files[entry[(space + 1)..]] = entry[..space];
        }
        if (json is null)
            throw new IOException($"{Target} did not say what it is: {LastLine(said)}");
        using JsonDocument answer = JsonDocument.Parse(json);
        JsonElement properties = answer.RootElement;
        return new Inspection(
            new ComputerCheck(
                properties.GetProperty("computer").GetString() ?? "",
                properties.GetProperty("user").GetString() ?? "",
                properties.GetProperty("os").GetString() ?? "",
                properties.GetProperty("signedIn").GetBoolean(),
                properties.GetProperty("locked").GetBoolean(),
                properties.GetProperty("freeGb").GetInt64()
            ),
            properties.GetProperty("beforeWindows10").GetBoolean(),
            properties.GetProperty("windowsX64").GetBoolean(),
            root,
            files
        );
    }

    /// <summary>Reads what the computer is and whether it has a desktop to use.</summary>
    public async Task<ComputerCheck> CheckAsync(CancellationToken cancellation = default) =>
        (await InspectAsync([], false, cancellation).ConfigureAwait(false)).Check;

    /// <summary>
    /// Sends the files of local folders that differ from what <paramref name="found"/> says the computer holds, all in
    /// one transfer: an archive for the next script to unpack, or, before Windows 10, which has no <c>tar</c>, one SFTP
    /// session that puts them in place. The folders are named by their path from the deployed folder.
    /// </summary>
    private async Task<Delivery> SendAsync(
        Inspection found,
        IReadOnlyList<(string Name, string Folder)> folders,
        CancellationToken cancellation
    )
    {
        Dictionary<string, (string Hash, string Path)> here = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, string folder) in folders)
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                await using FileStream stream = File.OpenRead(file);
                here[$@"{name}\{Path.GetRelativePath(folder, file).Replace('/', '\\')}"] = (
                    Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false)),
                    file
                );
            }
        }
        List<KeyValuePair<string, (string Hash, string Path)>> changed =
        [
            .. here.Where(pair => !found.Files.TryGetValue(pair.Key, out string? hash) || hash != pair.Value.Hash),
        ];
        List<string> extra = [.. found.Files.Keys.Where(file => !here.ContainsKey(file))];
        string? archiveName = null;

        if (changed.Count > 0 && found.BeforeWindows10)
        {
            string target = "/" + found.RootFolder.Replace('\\', '/');
            StringBuilder batch = new();
            IEnumerable<string> directories = changed
                .Select(pair => pair.Key[..pair.Key.LastIndexOf('\\')])
                .SelectMany(Ancestors)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in directories)
                batch.Append("-mkdir ").Append(SftpPath($"{target}/{directory}")).Append('\n');
            foreach (KeyValuePair<string, (string Hash, string Path)> pair in changed)
                batch
                    .Append("put ")
                    .Append(SftpPath(Path.GetFullPath(pair.Value.Path)))
                    .Append(' ')
                    .Append(SftpPath($"{target}/{pair.Key}"))
                    .Append('\n');
            string commands = Path.Combine(Path.GetTempPath(), $"unison-deploy-{Guid.NewGuid():N}.sftp");
            try
            {
                await File.WriteAllTextAsync(commands, batch.ToString(), cancellation).ConfigureAwait(false);
                await ProcessAsync("sftp", [.. Options(true), "-q", "-b", commands, Destination], null, cancellation).ConfigureAwait(false);
            }
            finally
            {
                File.Delete(commands);
            }
        }
        else if (changed.Count > 0)
        {
            string archive = Path.Combine(Path.GetTempPath(), $"unison-deploy-{Guid.NewGuid():N}.tar");
            try
            {
                await using (FileStream output = File.Create(archive))
                await using (TarWriter writer = new(output, TarEntryFormat.Pax))
                {
                    foreach (KeyValuePair<string, (string Hash, string Path)> pair in changed)
                        await writer.WriteEntryAsync(pair.Value.Path, pair.Key.Replace('\\', '/'), cancellation).ConfigureAwait(false);
                }
                archiveName = Path.GetFileName(archive);
                await ProcessAsync("scp", [.. Options(true), "-q", archive, $"{Destination}:{archiveName}"], null, cancellation)
                    .ConfigureAwait(false);
            }
            finally
            {
                File.Delete(archive);
            }
        }
        return new Delivery(archiveName, extra, changed.Count);
    }

    /// <summary>The part of a script, run with <c>$root</c> set, that unpacks what <see cref="SendAsync"/> sent and removes the files no longer wanted.</summary>
    private static string ApplyScript(Delivery delivery)
    {
        StringBuilder script = new();
        if (delivery.Archive is { } archive)
            script.Append(
                $$"""
                $archive = Join-Path $env:USERPROFILE '{{archive}}'
                try {
                    & tar.exe -xf $archive -C $root
                    if ($LASTEXITCODE -ne 0) { throw "tar failed with $LASTEXITCODE" }
                } finally { Remove-Item $archive -Force -ErrorAction SilentlyContinue }

                """
            );
        foreach (string file in delivery.Extra)
            script.Append("Remove-Item -LiteralPath (Join-Path $root ").Append(Quote(file)).Append(") -Force\n");
        return script.ToString();
    }

    /// <summary>
    /// Checks the computer, copies the host and the apps, and starts the host in its desktop with a new key; as
    /// administrator when <paramref name="elevated"/> and the account is one, which Windows then grants without asking.
    /// With <paramref name="preferInstalled"/>, a host installed on the computer that answers with
    /// <paramref name="sharedKey"/> is used as it is instead, and only the apps are copied. Problems a person can act on
    /// are in the answer.
    /// </summary>
    public async Task<PreparedComputer> PrepareAsync(
        string hostFolder,
        IReadOnlyList<AppDeployment> apps,
        int port = HostProtocol.DefaultPort,
        Action<string>? progress = null,
        CancellationToken cancellation = default,
        string? sharedKey = null,
        bool elevated = false,
        bool preferInstalled = false
    )
    {
        string address = await AddressAsync(cancellation).ConfigureAwait(false);
        string reachedAt = HostAddress ?? (port == HostProtocol.DefaultPort ? address : $"{address}:{port}");
        string? refused = null;
        if (preferInstalled && !string.IsNullOrEmpty(sharedKey))
        {
            progress?.Invoke("Looking for its installed host");
            (PreparedComputer? installed, refused) = await InstalledHostAsync(reachedAt, sharedKey, apps, progress, cancellation)
                .ConfigureAwait(false);
            if (installed is not null)
                return installed;
        }
        PreparedComputer Failed(string why) => new(Target, address, "", "", false, why);

        // One trip checks the computer, stops a host still running there (it holds its files open) and lists what it holds.
        progress?.Invoke("Checking");
        List<(string Name, string Folder)> folders = [("host", hostFolder), .. apps.Select(app => ("apps\\" + app.Name, app.Folder))];
        Inspection found = await InspectAsync([.. folders.Select(folder => folder.Name)], true, cancellation).ConfigureAwait(false);
        ComputerCheck check = found.Check;
        if (!check.SignedIn)
            return Failed($"{check.User} is not signed in on {check.Computer}: apps need a desktop.");

        if (!found.BeforeWindows10 && found.WindowsX64)
            folders[0] = ("host", PreferredHostFolder(hostFolder));
        string executable = File.Exists(Path.Combine(folders[0].Folder, AvaloniaExecutable)) ? AvaloniaExecutable : HostExecutable;
        progress?.Invoke("Copying the host and the apps");
        Delivery delivery = await SendAsync(found, folders, cancellation).ConfigureAwait(false);

        progress?.Invoke("Starting the host");
        string key = sharedKey ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string start = found.BeforeWindows10
            ? Windows7StartScript(key, apps, port, elevated, ApplyScript(delivery))
            : StartScript(key, apps, port, elevated, ApplyScript(delivery), executable);
        string answer = LastLine(await RunAsync(start, cancellation).ConfigureAwait(false));
        if (answer == "BUSY")
            return Failed(
                $"Port {port} of {check.Computer} is used by another program"
                    + (refused is null ? "." : $": a host there refused the run's key ({refused}).")
            );
        if (answer.Length != 64)
            return Failed($"The host did not start on {check.Computer}: {answer}");

        progress?.Invoke("Checking the connection");
        bool open = await PortOpenAsync(reachedAt, cancellation).ConfigureAwait(false);
        return new PreparedComputer(
            Target,
            reachedAt,
            key,
            answer,
            open,
            open
                ? null
                : $"Inbound TCP port {port} of {check.Computer} is blocked: allow it in its firewall."
                    + (check.Locked ? " Its desktop is also locked." : "")
        )
        { };
    }

    /// <summary>
    /// The host installed on the computer, when one answers at its address with the key: used as it is, the run's apps
    /// copied over SSH and listed for it. A host that answers but refuses says why, for when the port turns out taken.
    /// </summary>
    private async Task<(PreparedComputer? Ready, string? Refused)> InstalledHostAsync(
        string reachedAt,
        string key,
        IReadOnlyList<AppDeployment> apps,
        Action<string>? progress,
        CancellationToken cancellation
    )
    {
        if (!await PortOpenAsync(reachedAt, cancellation).ConfigureAwait(false))
            return (null, null);
        (string? fingerprint, HostInfo? info, string? refused) = await ConnectHostAsync(reachedAt, key, cancellation).ConfigureAwait(false);
        if (info is null)
            return (null, refused);
        if (apps.Count > 0)
        {
            List<(string Name, string Folder)> folders = [.. apps.Select(app => ("apps\\" + app.Name, app.Folder))];
            Inspection found = await InspectAsync([.. folders.Select(folder => folder.Name)], false, cancellation).ConfigureAwait(false);
            ComputerCheck check = found.Check;
            if (!string.Equals(check.User, info.User, StringComparison.OrdinalIgnoreCase))
                return (
                    new PreparedComputer(
                        Target,
                        reachedAt,
                        "",
                        "",
                        true,
                        $"The host installed on {info.Computer} runs as {info.User}, but SSH signs in as {check.User}: the run's apps would not reach it."
                    ),
                    null
                );
            progress?.Invoke("Copying the apps");
            Delivery delivery = await SendAsync(found, folders, cancellation).ConfigureAwait(false);
            // Paths relative to the file: the host finds the apps beside it.
            string listed = JsonSerializer.Serialize(
                [.. apps.Select(app => new CatalogueApp(app.Name, Path.Combine("apps", app.Name, app.Executable), app.Arguments))],
                ServerJson.Default.ListCatalogueApp
            );
            await RunAsync(
                    $$"""
                    $root = "{{Root}}"
                    {{ApplyScript(delivery)}}
                    [IO.File]::WriteAllText("$root\apps.json", {{Quote(listed)}})
                    """,
                    cancellation
                )
                .ConfigureAwait(false);
            _copied = true;
        }
        _installed = true;
        return (new PreparedComputer(Target, reachedAt, key, fingerprint ?? "", true, null, Installed: true), null);
    }

    /// <summary>
    /// Whether a host answers on the computer's port, and, given the lab's key, whether it is an installed host that
    /// takes it, or why not.
    /// </summary>
    public async Task<(bool PortOpen, bool? Installed, string? Refused)> HostAnswersAsync(
        string? labKey,
        int port = HostProtocol.DefaultPort,
        CancellationToken cancellation = default
    )
    {
        string address = await AddressAsync(cancellation).ConfigureAwait(false);
        string reachedAt = HostAddress ?? (port == HostProtocol.DefaultPort ? address : $"{address}:{port}");
        if (!await PortOpenAsync(reachedAt, cancellation).ConfigureAwait(false))
            return (false, null, null);
        if (labKey is not { Length: > 0 })
            return (true, null, null);
        (string? _, HostInfo? info, string? refused) = await ConnectHostAsync(reachedAt, labKey, cancellation).ConfigureAwait(false);
        return (true, info is not null, refused);
    }

    /// <summary>The host address and port of a direct-host lab computer, defaulting to <see cref="HostProtocol.DefaultPort"/>.</summary>
    public static string DirectAddress(Client.LabComputer computer)
    {
        string raw = computer.Address is { Length: > 0 } address ? address.Trim() : computer.Name.Trim();
        int colon = raw.LastIndexOf(':');
        return
            colon > 0
            && int.TryParse(
                raw[(colon + 1)..],
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out _
            )
            ? raw
            : $"{raw}:{HostProtocol.DefaultPort}";
    }

    /// <summary>Checks a computer with an installed host directly over TLS without SSH.</summary>
    public static async Task<Client.LabComputerCheck> CheckDirectHostAsync(
        string address,
        string? key,
        string? fingerprint = null,
        CancellationToken cancellation = default
    )
    {
        await using Driver.AutomationSession session = AppView.Session();
        try
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(TimeSpan.FromSeconds(70));
            Driver.Computer computer = await session
                .ConnectAsync(address, key, limit.Token, string.IsNullOrWhiteSpace(fingerprint) ? null : fingerprint)
                .ConfigureAwait(false);
            HostInfo info = computer.Info ?? throw new InvalidOperationException("The host did not say what it is.");
            return new Client.LabComputerCheck(
                null,
                info.Computer,
                info.User,
                info.Os,
                SignedIn: true,
                Locked: false,
                FreeGb: 0,
                HostPort: true,
                Installed: true
            );
        }
        catch (Exception exception)
            when (exception
                    is Driver.AutomationFailedException
                        or StreamJsonRpc.RemoteRpcException
                        or IOException
                        or SocketException
                        or InvalidOperationException
                        or System.Security.Authentication.AuthenticationException
                        or OperationCanceledException
            )
        {
            cancellation.ThrowIfCancellationRequested();
            return new Client.LabComputerCheck(
                exception is OperationCanceledException ? $"The host at {address} did not answer in time." : exception.Message
            );
        }
    }

    /// <summary>
    /// Prepares a computer with an installed host directly over TLS without SSH: connects, uploads changed app files via
    /// the host's file API into <c>deployed\apps\&lt;appName&gt;\...</c>, and writes <c>deployed\apps.json</c>.
    /// </summary>
    public static async Task<PreparedComputer> PrepareDirectHostAsync(
        string target,
        string address,
        string? key,
        string? fingerprint,
        IReadOnlyList<AppDeployment> apps,
        Action<string>? progress = null,
        CancellationToken cancellation = default
    )
    {
        await using Driver.AutomationSession session = AppView.Session();
        try
        {
            progress?.Invoke("Connecting to installed host");
            Driver.Computer computer = await session
                .ConnectAsync(address, key, cancellation, string.IsNullOrWhiteSpace(fingerprint) ? null : fingerprint)
                .ConfigureAwait(false);
            HostInfo info = computer.Info ?? throw new InvalidOperationException("The host did not say what it is.");
            string resolvedFingerprint = computer.Fingerprint ?? fingerprint ?? "";
            if (apps.Count > 0)
            {
                progress?.Invoke("Uploading apps to host");
                string filesRoot = info.Files.TrimEnd('\\', '/');
                string hostBase = string.Equals(Path.GetFileName(filesRoot), "files", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(filesRoot) ?? filesRoot
                    : filesRoot;
                string deployedRoot = $@"{hostBase}\deployed";

                foreach (AppDeployment app in apps)
                {
                    string appRemoteRoot = $@"{deployedRoot}\apps\{app.Name}";
                    Dictionary<string, Dictionary<string, HostFile>> remoteByDir = new(StringComparer.OrdinalIgnoreCase);
                    foreach (string localFile in Directory.EnumerateFiles(app.Folder, "*", SearchOption.AllDirectories))
                    {
                        string relative = Path.GetRelativePath(app.Folder, localFile).Replace('/', '\\');
                        string remotePath = $@"{appRemoteRoot}\{relative}";
                        string remoteDir = Path.GetDirectoryName(remotePath)!;
                        if (!remoteByDir.TryGetValue(remoteDir, out Dictionary<string, HostFile>? existing))
                        {
                            IReadOnlyList<HostFile> listedFiles = await computer
                                .FilesAsync(remoteDir, "*", cancellation)
                                .ConfigureAwait(false);
                            existing = new Dictionary<string, HostFile>(StringComparer.OrdinalIgnoreCase);
                            foreach (HostFile hf in listedFiles)
                                existing[Path.GetFileName(hf.Path)] = hf;
                            remoteByDir[remoteDir] = existing;
                        }
                        FileInfo localInfo = new(localFile);
                        if (
                            existing.TryGetValue(localInfo.Name, out HostFile? remoteFile)
                            && remoteFile.Length == localInfo.Length
                            && remoteFile.ModifiedUtc >= localInfo.LastWriteTimeUtc.AddSeconds(-2)
                        )
                            continue;
                        await using FileStream content = File.OpenRead(localFile);
                        await computer.WriteFileAsync(remotePath, content, cancellation).ConfigureAwait(false);
                    }
                }

                string listed = JsonSerializer.Serialize(
                    [.. apps.Select(app => new CatalogueApp(app.Name, Path.Combine("apps", app.Name, app.Executable), app.Arguments))],
                    ServerJson.Default.ListCatalogueApp
                );
                using MemoryStream catalogue = new(Encoding.UTF8.GetBytes(listed));
                await computer.WriteFileAsync($@"{deployedRoot}\apps.json", catalogue, cancellation).ConfigureAwait(false);
            }
            return new PreparedComputer(target, address, key ?? "", resolvedFingerprint, PortOpen: true, Problem: null, Installed: true);
        }
        catch (Exception exception)
            when (exception
                    is Driver.AutomationFailedException
                        or StreamJsonRpc.RemoteRpcException
                        or IOException
                        or SocketException
                        or InvalidOperationException
                        or System.Security.Authentication.AuthenticationException
                        or OperationCanceledException
            )
        {
            cancellation.ThrowIfCancellationRequested();
            return new PreparedComputer(target, address, "", "", PortOpen: false, Problem: exception.Message, Installed: true);
        }
    }

    /// <summary>Connects to the host at an address with a key: its fingerprint and what it is, or why it refused.</summary>
    private static async Task<(string? Fingerprint, HostInfo? Info, string? Refused)> ConnectHostAsync(
        string reachedAt,
        string key,
        CancellationToken cancellation
    )
    {
        await using Driver.AutomationSession session = AppView.Session();
        try
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            Driver.Computer computer = await session.ConnectAsync(reachedAt, key, limit.Token).ConfigureAwait(false);
            return (
                computer.Fingerprint ?? "",
                computer.Info ?? throw new InvalidOperationException("The host did not say what it is."),
                null
            );
        }
        catch (Exception exception)
            when (exception
                    is Driver.AutomationFailedException
                        or StreamJsonRpc.RemoteRpcException
                        or IOException
                        or SocketException
                        or InvalidOperationException
                        or System.Security.Authentication.AuthenticationException
                        or OperationCanceledException
            )
        {
            cancellation.ThrowIfCancellationRequested();
            return (null, null, exception.Message);
        }
    }

    /// <summary>Whether an address with its port, or the host's usual one, answers.</summary>
    private static Task<bool> PortOpenAsync(string reachedAt, CancellationToken cancellation)
    {
        int colon = reachedAt.LastIndexOf(':');
        return colon > 0
            ? PortOpenAsync(
                reachedAt[..colon],
                int.Parse(reachedAt[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture),
                cancellation
            )
            : PortOpenAsync(reachedAt, HostProtocol.DefaultPort, cancellation);
    }

    private bool _installed;
    private bool _copied;

    /// <summary>
    /// Stops the host started by <see cref="PrepareAsync"/> and removes everything copied; leaves an installed host as it
    /// was, less the run's apps.
    /// </summary>
    public async Task CleanAsync(CancellationToken cancellation = default)
    {
        if (_installed && !_copied)
            return;
        // Keep the deployed host and app folders cached so subsequent runs only transfer SHA-256 diffs.
        string script = $$"""
            $root = "{{Root}}"
            Get-Process Unison.Host,Unison.Host.Avalonia -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$root\*" } | Stop-Process -Force
            Start-Sleep -Milliseconds 150
            Remove-Item "$root\session.json","$root\apps.json" -Force -ErrorAction SilentlyContinue
            """;
        await RunAsync(script, cancellation).ConfigureAwait(false);
    }

    private static string StartScript(string key, IReadOnlyList<AppDeployment> apps, int port, bool elevated, string applied, string executable)
    {
        string catalogue = string.Join(
            ",",
            apps.Select(app =>
                $"@{{ name = {Quote(app.Name)}; executable = (Join-Path \"$root\\apps\\\" {Quote(app.Name + "\\" + app.Executable)}); arguments = @({string.Join(",", app.Arguments.Select(Quote))}) }}"
            )
        );
        return $$"""
            $root = "{{Root}}"
            $port = {{port}}
            {{applied}}
            if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { 'BUSY'; return }
            $print = "$env:LOCALAPPDATA\Unison\Automation\host-$port.fingerprint"
            Remove-Item $print -Force -ErrorAction SilentlyContinue
            $settings = "$root\session.json"
            $json = @{ key = '{{key}}'; port = $port; catalogue = @({{catalogue}}) } | ConvertTo-Json -Depth 5 -Compress
            [IO.File]::WriteAllText($settings, $json)
            $name = 'UnisonHost' + [guid]::NewGuid().ToString('N')
            $action = New-ScheduledTaskAction -Execute "$root\host\{{executable}}" -Argument "--settings `"$settings`"" -WorkingDirectory "$root\host"
            $principal = New-ScheduledTaskPrincipal -UserId "$env:COMPUTERNAME\$env:USERNAME" -LogonType Interactive -RunLevel {{(
                elevated ? "Highest" : "Limited"
            )}}
            $options = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 0)
            Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Settings $options -Force | Out-Null
            $why = ''
            try {
                Start-ScheduledTask -TaskName $name
                for ($i = 0; $i -lt 240 -and -not (Test-Path $print); $i++) { Start-Sleep -Milliseconds 250 }
                if (-not (Test-Path $print)) {
                    $info = Get-ScheduledTaskInfo -TaskName $name
                    $running = @(Get-Process Unison.Host,Unison.Host.Avalonia -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$root\*" }).Count
                    $why = "task result 0x{0:X}, host processes $running" -f $info.LastTaskResult
                }
            } finally { Unregister-ScheduledTask -TaskName $name -Confirm:$false }
            if (Test-Path $print) { (Get-Content $print -Raw).Trim() } else { "no fingerprint after 60 s ($why)" }
            """;
    }

    /// <summary>A folder and the folders it is in, outermost first, with forward slashes.</summary>
    private static IEnumerable<string> Ancestors(string directory)
    {
        string[] parts = directory.Split('\\', '/');
        for (int count = 1; count <= parts.Length; count++)
            yield return string.Join('/', parts.Take(count));
    }

    /// <summary>A path as an SFTP batch command takes it: forward slashes, quoted.</summary>
    private static string SftpPath(string path) => "\"" + path.Replace('\\', '/') + "\"";

    /// <summary>
    /// <see cref="StartScript"/> for Windows 7: the task is made from XML with <c>schtasks.exe</c>, elevated when asked; the deployed folder stands as <c>@ROOT@</c> in its settings until the computer says where it is.
    /// </summary>
    private static string Windows7StartScript(string key, IReadOnlyList<AppDeployment> apps, int port, bool elevated, string applied)
    {
        string settings = JsonSerializer.Serialize(
            new HostStart(
                key,
                port,
                null,
                [.. apps.Select(app => new CatalogueApp(app.Name, $@"@ROOT@\apps\{app.Name}\{app.Executable}", app.Arguments))]
            ),
            ServerJson.Default.HostStart
        );
        return $$"""
            $root = "{{Root}}"
            $port = {{port}}
            {{applied}}
            if (@([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object { $_.Port -eq $port }).Count -gt 0) { 'BUSY'; return }
            $print = "$env:LOCALAPPDATA\Unison\Automation\host-$port.fingerprint"
            Remove-Item $print -Force -ErrorAction SilentlyContinue
            $folder = (Resolve-Path $root).Path
            $settings = "$folder\session.json"
            [IO.File]::WriteAllText($settings, {{Quote(settings)}}.Replace('@ROOT@', $folder.Replace('\', '\\')))
            function Invoke-Schtasks {
                # Its complaints go to standard error, which would stop the script before its exit code is read.
                $ErrorActionPreference = 'Continue'
                $said = & schtasks.exe @args 2>&1 | Out-String
                if ($LASTEXITCODE -ne 0) { throw "schtasks $($args[0]) failed: $($said.Trim())" }
                $said
            }
            function Xml([string] $text) { [Security.SecurityElement]::Escape($text) }
            $name = 'UnisonHost' + [guid]::NewGuid().ToString('N')
            $hostFolder = "$folder\host"
            $task = @"
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Principals><Principal id="User"><UserId>$(Xml "$env:COMPUTERNAME\$env:USERNAME")</UserId><LogonType>InteractiveToken</LogonType><RunLevel>{{(
                elevated ? "HighestAvailable" : "LeastPrivilege"
            )}}</RunLevel></Principal></Principals>
              <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>
              <Actions Context="User"><Exec><Command>$(Xml "$hostFolder\{{HostExecutable}}")</Command><Arguments>$(Xml "--settings `"$settings`"")</Arguments><WorkingDirectory>$(Xml $hostFolder)</WorkingDirectory></Exec></Actions>
            </Task>
            "@
            $definition = "$folder\task.xml"
            [IO.File]::WriteAllText($definition, $task, [Text.Encoding]::Unicode)
            Invoke-Schtasks /Create /TN $name /XML $definition /F | Out-Null
            $why = ''
            try {
                Invoke-Schtasks /Run /TN $name | Out-Null
                for ($i = 0; $i -lt 240 -and -not (Test-Path $print); $i++) { Start-Sleep -Milliseconds 250 }
                if (-not (Test-Path $print)) {
                    $result = @((Invoke-Schtasks /Query /TN $name /V /FO LIST) -split "`n" | Where-Object { $_ -match 'Last Result' }) -join ' '
                    $running = @(Get-Process Unison.Host,Unison.Host.Avalonia -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$root\*" }).Count
                    $why = "$($result.Trim()), host processes $running"
                }
            } finally {
                Invoke-Schtasks /Delete /TN $name /F | Out-Null
                Remove-Item $definition -Force -ErrorAction SilentlyContinue
            }
            # Windows PowerShell 2.0 wraps its own output at 80 columns.
            if (Test-Path $print) { [Console]::Out.WriteLine([IO.File]::ReadAllText($print).Trim()) } else { [Console]::Out.WriteLine("no fingerprint after 60 s ($why)") }
            """;
    }

    /// <summary>The address SSH resolves the computer's name to.</summary>
    private async Task<string> AddressAsync(CancellationToken cancellation)
    {
        if (Endpoint is { } endpoint)
            return endpoint.Address;
        string settings = await ProcessAsync("ssh", ["-G", Target], null, cancellation).ConfigureAwait(false);
        foreach (string line in settings.Split('\n'))
        {
            if (line.StartsWith("hostname ", StringComparison.OrdinalIgnoreCase))
                return line["hostname ".Length..].Trim();
        }
        return Target;
    }

    private static async Task<bool> PortOpenAsync(string address, int port, CancellationToken cancellation)
    {
        using TcpClient client = new();
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await client.ConnectAsync(address, port, limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>
    /// Runs a PowerShell script on the computer over SSH; what it printed. Windows PowerShell 2.0 reads standard input
    /// itself unless told not to.
    /// </summary>
    public async Task<string> RunAsync(string script, CancellationToken cancellation = default) =>
        await ProcessAsync(
                "ssh",
                [
                    .. Options(false),
                    Destination,
                    "powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass " + "-InputFormat None -EncodedCommand " + ReadScript,
                ],
                "$ErrorActionPreference = 'Stop'\n$ProgressPreference = 'SilentlyContinue'\n" + script + "\n",
                cancellation
            )
            .ConfigureAwait(false);

    private static async Task<string> ProcessAsync(
        string program,
        IEnumerable<string> arguments,
        string? input,
        CancellationToken cancellation
    )
    {
        ProcessStartInfo start = new(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        using CancellationTokenRegistration stop = cancellation.Register(() =>
        {
            try
            {
                process.Kill(true);
            }
            catch (InvalidOperationException)
            {
                // It ended.
            }
        });
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellation);
        Task<string> errors = process.StandardError.ReadToEndAsync(cancellation);
        if (input is not null)
            await process.StandardInput.WriteAsync(input.Replace("\r\n", "\n", StringComparison.Ordinal)).ConfigureAwait(false);
        process.StandardInput.Close();
        await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        string said = await output.ConfigureAwait(false);
        string complaint = await errors.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"{program} failed ({process.ExitCode}): {FirstLine(complaint.Length > 0 ? complaint : said)}");
        return said;
    }

    private static string FirstLine(string text) => text.Trim().Split('\n')[0].Trim();

    private static string LastLine(string text) =>
        text.Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.Length > 0) ?? "";

    private static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
}
