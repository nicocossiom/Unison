using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A computer of the server as the Computers area shows it: a card to choose.</summary>
public sealed partial class ComputerCard(ComputersViewModel page, ServerComputer computer) : ObservableObject
{
    /// <summary>The computer, as the server last said.</summary>
    public ServerComputer Computer { get; private set; } = computer;

    /// <summary>Its name.</summary>
    public string Name => Computer.Name;

    /// <summary>What it is called on its card: a machine by its system, "Windows 11"; others by their name.</summary>
    public string Title => IsVirtual ? page.SystemOf(Computer.Pool) : Name;

    /// <summary>What tells a machine from the others of its system: the end of its name.</summary>
    public string Tag => IsVirtual ? "#" + Name[(Name.LastIndexOf('-') + 1)..] : "";

    /// <summary>Whether it is the server's own desktop.</summary>
    public bool IsThis => Computer.Kind == "this";

    /// <summary>Whether it is a virtual machine the server started.</summary>
    public bool IsVirtual => Computer.Kind == "vm";

    /// <summary>Whether it is a computer connected to the server.</summary>
    public bool IsConnected => Computer.Kind == "lab";

    /// <summary>Whether no one is using it.</summary>
    public bool Available => Computer.State == "available";

    /// <summary>Whether it is in a run now.</summary>
    public bool InRun => Computer.State == "in run";

    /// <summary>Whether its host is up, so its desktop can be seen.</summary>
    public bool Live => Computer.Live;

    /// <summary>Whether the person may give it back or give it more time: a machine got by hand.</summary>
    public bool Held => IsVirtual && Computer.State is "in use" or "kept";

    /// <summary>What kind of computer it is, in words; for a connected one, how it is reached when that is known.</summary>
    public string KindText =>
        IsThis ? UiText.TheServerSOwnDesktop
        : IsVirtual ? UiText.VirtualMachine
        : Destination.Length > 0 ? Destination
        : UiText.ConnectedComputer;

    /// <summary>Where SSH goes for a connected computer: "tester@192.0.2.5"; empty when not known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KindText))]
    public partial string Destination { get; internal set; } = "";

    /// <summary>Whether its state is worth a tag: only while someone or a run has it.</summary>
    public bool Busy => !Available;

    /// <summary>Its state in a word or two.</summary>
    public string StateText =>
        Computer.State switch
        {
            "available" => UiText.Spanish ? "Disponible" : "Available",
            "in run" => UiText.InARun,
            "in use" => UiText.Occupied,
            "kept" => UiText.Spanish ? "Reservado" : "Kept",
            _ => Computer.State,
        };

    /// <summary>Who has it and until when; empty when nobody has it.</summary>
    public string Holder =>
        Computer.UsedBy is { Length: > 0 } user
            ? Computer.Until is { } until
                ? (UiText.Spanish ? $"{user} · hasta {until.LocalDateTime:dd MMM HH:mm}" : $"{user} · until {until.LocalDateTime:dd MMM HH:mm}")
                : user
            : "";

    /// <summary>Whether it is the one shown below.</summary>
    [ObservableProperty]
    public partial bool Chosen { get; set; }

    /// <summary>Shows it below.</summary>
    [RelayCommand]
    public void Choose() => page.Choose(this);

    /// <summary>Takes what the server says of it now; true when something changed.</summary>
    internal bool Update(ServerComputer now)
    {
        if (now == Computer)
            return false;
        Computer = now;
        OnPropertyChanged(string.Empty);
        return true;
    }
}

/// <summary>How a pool's machines are described.</summary>
internal static class PoolWords
{
    /// <summary>The system in full and the size of its machines: "Windows 11 Pro (core) · 4 GB memory · 2 processors".</summary>
    /// <param name="pool">Virtual machine pool whose configuration is shown.</param>
    /// <returns>Operating system and resource limits for one machine.</returns>
    public static string Details(ServerPool pool) =>
        string.Join(
            " · ",
            new[]
            {
                pool.Os.Length > 0 ? pool.Os : pool.Name,
                (UiText.Spanish ? $"{pool.MemoryMb / 1024.0:0.#} GB de memoria" : $"{pool.MemoryMb / 1024.0:0.#} GB memory"),
                pool.Cpus == 1 ? UiText.Label1Processor : UiText.Spanish ? $"{pool.Cpus} procesadores" : $"{pool.Cpus} processors",
                pool.DiskGb is { } disk ? (UiText.Spanish ? $"{disk} GB de espacio en disco" : $"{disk} GB disk") : null,
            }.OfType<string>()
        );
}

/// <summary>A pool of virtual machines: how many run of how many it may, and getting one by hand.</summary>
public sealed partial class PoolCard(ComputersViewModel page, ServerPool pool) : ObservableObject
{
    /// <summary>The pool, as the server last said.</summary>
    public ServerPool Pool { get; private set; } = pool;

    /// <summary>What its machines run, as people know it: "Windows 11".</summary>
    public string Os => Pool.Os.Length > 0 ? Pool.Family : Pool.Name;

    /// <summary>The system in full and the size of its machines.</summary>
    public string Details => PoolWords.Details(Pool);

    /// <summary>The memory of the next machine got, in GB.</summary>
    [ObservableProperty]
    public partial decimal MemoryGb { get; set; } = pool.MemoryMb / 1024m;

    /// <summary>The processors of the next machine got.</summary>
    [ObservableProperty]
    public partial decimal Cpus { get; set; } = pool.Cpus;

    /// <summary>The disk of the next machine got, in GB; null for the template's own.</summary>
    [ObservableProperty]
    public partial decimal? DiskGb { get; set; } = pool.DiskGb;

    /// <summary>Whether the next machine from this pool is kept with its changes for longer.</summary>
    [ObservableProperty]
    public partial bool Keep { get; set; }

    /// <summary>For how many hours the next machine from this pool is kept.</summary>
    [ObservableProperty]
    public partial decimal Hours { get; set; } = 2;

    partial void OnKeepChanged(bool value) => Hours = value ? 24 : 2;

    /// <summary>Whether the size of the next machine is shown to change.</summary>
    [ObservableProperty]
    public partial bool Sizing { get; set; }

    /// <summary>Shows or hides the size of the next machine.</summary>
    [RelayCommand]
    public void ToggleSizing() => Sizing = !Sizing;

    /// <summary>The most processors a machine may have: the server's computer's.</summary>
    public decimal MostCpus => Math.Max(1, page.Main.Info?.Cores ?? 1);

    /// <summary>The most memory a machine may have, in GB: three quarters of the server's computer's.</summary>
    public decimal MostMemoryGb => Math.Max(1, Math.Floor((page.Main.Info?.MemoryMB ?? 4096) * 3m / 4 / 1024));

    /// <summary>The size asked for, or null when it is the pool's own.</summary>
    internal MachineSize? Size()
    {
        MachineSize asked = new((int)(MemoryGb * 1024), (int)Cpus, DiskGb is { } disk ? (int)disk : null);
        return asked == new MachineSize(Pool.MemoryMb, Pool.Cpus, Pool.DiskGb) ? null : asked;
    }

    /// <summary>How many run, of how many it may run, in words.</summary>
    public string Capacity => (UiText.Spanish ? $"{Pool.Running} de {Pool.Max} en ejecución" : $"{Pool.Running} of {Pool.Max} running");

    /// <summary>How full it is, from 0 to 100.</summary>
    public double Fill => Pool.Max == 0 ? 0 : 100.0 * Pool.Running / Pool.Max;

    /// <summary>Whether people may get machines from it by hand, rather than only runs.</summary>
    public bool ByHand => !Pool.RunsOnly;

    /// <summary>Whether it has room for another machine.</summary>
    public bool Room => Pool.Running < Pool.Max;

    /// <summary>Gets a machine from it for the person signed in.</summary>
    /// <returns>A task representing the virtual machine reservation.</returns>
    [RelayCommand]
    public Task GetAsync() => page.GetAsync(this);

    /// <summary>Takes what the server says of it now.</summary>
    internal void Update(ServerPool now)
    {
        if (now == Pool)
            return;
        Pool = now;
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>One thing a check of a computer found: good, bad, or only so.</summary>
/// <param name="Text">What it found.</param>
/// <param name="Good">True when it helps runs, false when it stands in their way, null when it is only so.</param>
public sealed record CheckLine(string Text, bool? Good)
{
    /// <summary>Whether it helps runs.</summary>
    public bool Pass => Good == true;

    /// <summary>Whether it stands in their way.</summary>
    public bool Fail => Good == false;

    /// <summary>Whether it is only so.</summary>
    public bool Neutral => Good is null;
}

/// <summary>Adding or changing a computer connected over SSH: its name, how to reach it, a check, and saving it.</summary>
public sealed partial class LabComputerForm(ComputersViewModel page, LabComputer? editing) : ObservableObject
{
    /// <summary>The name of the computer changed; null for a new one.</summary>
    public string? Replacing { get; } = editing?.Name;

    /// <summary>Whether it adds a computer.</summary>
    public bool IsNew => Replacing is null;

    /// <summary>Its heading.</summary>
    public string Heading => IsNew ? UiText.AddComputer : "Edit";

    /// <summary>Whether the server connects directly to the installed host without SSH.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseSsh))]
    public partial bool DirectHost { get; set; } = editing?.DirectHost ?? false;

    /// <summary>Whether the server connects over SSH.</summary>
    public bool UseSsh
    {
        get => !DirectHost;
        set => DirectHost = !value;
    }

    /// <summary>How setups and people name it.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(CheckCommand))]
    public partial string Name { get; set; } = editing?.Name ?? "";

    /// <summary>Its address or host name.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    public partial string Address { get; set; } = editing?.Address ?? "";

    /// <summary>The key of the installed host (optional if matching server's lab key).</summary>
    [ObservableProperty]
    public partial string HostKey { get; set; } = editing?.HostKey ?? "";

    /// <summary>The SHA-256 fingerprint of the installed host's certificate (optional).</summary>
    [ObservableProperty]
    public partial string HostFingerprint { get; set; } = editing?.HostFingerprint ?? "";

    /// <summary>Who SSH signs in as.</summary>
    [ObservableProperty]
    public partial string User { get; set; } = editing?.User ?? "";

    /// <summary>Its SSH port; 22 when empty.</summary>
    [ObservableProperty]
    public partial decimal? Port { get; set; } = editing?.Port;

    /// <summary>The private key on the server's computer.</summary>
    [ObservableProperty]
    public partial string KeyFile { get; set; } = editing?.KeyFile ?? "";

    /// <summary>Whether it is being checked.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Idle))]
    public partial bool Checking { get; private set; }

    /// <summary>Whether it is being saved.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Idle))]
    public partial bool Saving { get; private set; }

    /// <summary>Whether nothing is going on, so it may be checked or saved.</summary>
    public bool Idle => !Checking && !Saving;

    /// <summary>What the last check found.</summary>
    public ObservableCollection<CheckLine> Found { get; } = [];

    /// <summary>The computer as typed.</summary>
    internal LabComputer Computer() =>
        DirectHost
            ? new LabComputer(
                Name.Trim(),
                Address.Trim(),
                DirectHost: true,
                HostKey: HostKey.Trim(),
                HostFingerprint: HostFingerprint.Trim()
            )
            : new LabComputer(Name.Trim(), Address.Trim(), User.Trim(), Port is { } port ? (int)port : null, KeyFile.Trim());

    /// <summary>Parses JSON connection info copied from an installed host and fills the form fields.</summary>
    /// <param name="json">Contents of an exported Host connection file.</param>
    /// <returns>True when the connection details could be applied.</returns>
    public bool ApplyConnectionJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            page.Main.Say(UiText.TheClipboardIsEmpty);
            return false;
        }
        try
        {
            HostConnectionFile? info = JsonSerializer.Deserialize(json.Trim(), ClientJson.Default.HostConnectionFile);
            if (info is null || (string.IsNullOrWhiteSpace(info.Name) && string.IsNullOrWhiteSpace(info.Address)))
            {
                page.Main.Say(UiText.ClipboardDoesNotContainHostConnectionInfo);
                return false;
            }
            DirectHost = true;
            if (!string.IsNullOrWhiteSpace(info.Name))
                Name = info.Name.Trim();
            if (!string.IsNullOrWhiteSpace(info.Address))
                Address = info.Address.Trim();
            HostKey = info.Key?.Trim() ?? "";
            HostFingerprint = info.Fingerprint?.Trim() ?? "";
            page.Main.Say(UiText.FilledConnectionInfoFromClipboard);
            return true;
        }
        catch (JsonException)
        {
            page.Main.Say(UiText.ClipboardDoesNotContainValidHostConnection);
            return false;
        }
    }

    private bool CanSave() => !string.IsNullOrWhiteSpace(Name);
    private bool CanCheck() => CanSave() || !string.IsNullOrWhiteSpace(Address);

    /// <summary>Checks the connection from the server.</summary>
    /// <returns>A task that completes after the connectivity check.</returns>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    public async Task CheckAsync()
    {
        if (Name.Trim().Length == 0 && Address.Trim().Length == 0)
        {
            Found.Clear();
            Found.Add(new CheckLine(UiText.GiveItANameOrAnAddress, false));
            return;
        }
        LabComputer computer = Computer();
        if (computer.Name.Length == 0)
            computer = computer with { Name = computer.Address ?? "" };
        Checking = true;
        Found.Clear();
        LabComputerCheck? check = null;
        await page.Main.TryAsync(async client => check = await client.Server.CheckLabComputerAsync(computer));
        Checking = false;
        if (check is null)
            return;
        foreach (CheckLine line in Lines(check, page.Main.Info?.Computer))
            Found.Add(line);
    }

    /// <summary>What a check found, line by line.</summary>
    private static IEnumerable<CheckLine> Lines(LabComputerCheck check, string? server)
    {
        if (check.Problem is { } problem)
        {
            yield return new CheckLine(problem, false);
            yield break;
        }
        yield return new CheckLine($"{check.Computer} · {check.Os}", true);
        yield return check.SignedIn
            ? new CheckLine(UiText.Spanish ? $"{check.User} ha iniciado sesión" : $"{check.User} is signed in", true)
            : new CheckLine(UiText.Spanish ? $"{check.User} debe iniciar sesión para que las pruebas puedan usar su escritorio." : $"{check.User} is not signed in: runs need their desktop", false);
        if (check.Locked)
            yield return new CheckLine(UiText.ItsDesktopIsLocked, null);
        if (check.FreeGb > 0)
            yield return new CheckLine((UiText.Spanish ? $"{check.FreeGb} GB libres en disco" : $"{check.FreeGb} GB of disk left"), check.FreeGb >= 2 ? null : false);
        yield return check switch
        {
            { Installed: true } => new CheckLine(UiText.ItsInstalledHostAnswered, true),
            { HostProblem: { } refused } => new CheckLine((UiText.Spanish ? $"El Host responde, pero rechaza la clave del laboratorio: {refused}" : $"A host answers but refuses the lab key: {refused}"), false),
            { HostPort: true } => new CheckLine(UiText.AHostAnswersOnItsPort, null),
            _ => new CheckLine(
                UiText.Spanish
                    ? $"El Host no responde en el puerto {HostProtocol.DefaultPort}{(server is { Length: > 0 } ? $" al conectar desde {server}" : "")}. Se copiará el Host en cada ejecución."
                    : $"No host answers on port {HostProtocol.DefaultPort}{(server is { Length: > 0 } ? $" from {server}" : "")}: each run copies one",
                null
            ),
        };
    }

    /// <summary>Saves it to the server.</summary>
    /// <returns>A task that completes after attempting to save the computer.</returns>
    [RelayCommand(CanExecute = nameof(CanSave))]
    public async Task SaveAsync()
    {
        Saving = true;
        await page.SaveAsync(this);
        Saving = false;
    }

    /// <summary>Closes it, unsaved.</summary>
    [RelayCommand]
    public void Cancel() => page.CloseForm();
}

/// <summary>
/// Computers: the server's own desktop, its virtual machines by pool, and the computers connected to it; getting a
/// machine by hand; adding, changing and removing connected computers; and for the one chosen, its desktop live and
/// how busy it is.
/// </summary>
public sealed partial class ComputersViewModel(MainViewModel main) : PageViewModel(main)
{
    /// <summary>The server's own desktop, when runs may use it.</summary>
    [ObservableProperty]
    public partial ComputerCard? ThisComputer { get; private set; }

    /// <summary>The virtual machines running.</summary>
    public ObservableCollection<ComputerCard> Machines { get; } = [];

    /// <summary>The computers connected to the server.</summary>
    public ObservableCollection<ComputerCard> Connected { get; } = [];

    /// <summary>The pools of virtual machines.</summary>
    public ObservableCollection<PoolCard> Pools { get; } = [];

    /// <summary>How many computers are available, in use and in runs, in words.</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    /// <summary>The computer chosen.</summary>
    [ObservableProperty]
    public partial ComputerCard? Chosen { get; private set; }

    /// <summary>The desktop of the computer chosen, when its host is up.</summary>
    [ObservableProperty]
    public partial ScreenViewModel? Screen { get; private set; }

    /// <summary>How busy the computer chosen has been lately, when its host is up.</summary>
    [ObservableProperty]
    public partial MonitorViewModel? Monitor { get; private set; }

    /// <summary>Whether a machine is kept, with its changes, for longer.</summary>
    [ObservableProperty]
    public partial bool Keep { get; set; }

    /// <summary>For how many hours.</summary>
    [ObservableProperty]
    public partial decimal Hours { get; set; } = 2;

    /// <summary>Whether a machine is being started.</summary>
    [ObservableProperty]
    public partial bool Getting { get; private set; }

    /// <summary>Whether giving back the machine chosen waits to be confirmed.</summary>
    [ObservableProperty]
    public partial bool ConfirmingRelease { get; private set; }

    /// <summary>Whether the person may get machines and give them back: testers and admins.</summary>
    public bool CanGet => Main.Info?.Tester == true;

    /// <summary>Whether the person may add, change and remove connected computers: admins.</summary>
    public bool CanManage => Main.IsAdmin;

    /// <summary>How the server reaches each connected computer, by name; known to admins only.</summary>
    private Dictionary<string, LabComputer> _labs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The computer being added or changed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewForm), nameof(EditForm))]
    public partial LabComputerForm? Form { get; private set; }

    /// <summary>The form of a computer being added, shown with the connected computers.</summary>
    public LabComputerForm? NewForm => Form is { IsNew: true } form ? form : null;

    /// <summary>The form of the computer chosen being changed, shown in its detail.</summary>
    public LabComputerForm? EditForm => Form is { IsNew: false } form ? form : null;

    /// <summary>Whether removing the computer chosen waits to be confirmed.</summary>
    [ObservableProperty]
    public partial bool ConfirmingRemove { get; private set; }

    /// <summary>How the server reaches a connected computer, in words: "Host PC-1:47900" or "SSH tester@192.0.2.5:2222"; empty when not known.</summary>
    internal string DestinationOf(string name)
    {
        if (!_labs.TryGetValue(name, out LabComputer? lab))
            return "";
        if (lab.DirectHost)
            return $"Host {(lab.Address is { Length: > 0 } addr ? addr : lab.Name)}";
        string ssh =
            (lab.User is { Length: > 0 } user ? user + "@" : "")
            + (lab.Address is { Length: > 0 } address ? address : lab.Name)
            + (lab.Port is { } port ? $":{port}" : "");
        return !string.Equals(ssh, name, StringComparison.OrdinalIgnoreCase) ? $"SSH {ssh}" : "";
    }

    /// <summary>Opens the form to add a computer.</summary>
    [RelayCommand]
    public void AddComputer() => Form = new LabComputerForm(this, null);

    /// <summary>Imports one or more <c>.unisonhost.json</c> connection files exported by installed hosts.</summary>
    /// <returns>A task that completes when import finishes or the picker is cancelled.</returns>
    [RelayCommand]
    public async Task ImportComputersAsync()
    {
        if (Main.Files is null)
            return;
        IReadOnlyList<PickedFile> files = await Main.Files.PickMultipleAsync(
            UiText.ImportComputers,
            UiText.UnisonHostConnectionUnisonhostJson,
            ["*.unisonhost.json", "*.json"],
            ["application/json"]
        );
        if (files.Count == 0)
            return;
        List<LabComputer> parsed = [];
        List<string> skipped = [];
        foreach (PickedFile file in files)
        {
            try
            {
                await using Stream stream = await file.Open();
                using StreamReader reader = new(stream);
                string text = await reader.ReadToEndAsync();
                HostConnectionFile? info = JsonSerializer.Deserialize(text, ClientJson.Default.HostConnectionFile);
                string fallbackName = file.Name.EndsWith(".unisonhost.json", StringComparison.OrdinalIgnoreCase)
                    ? file.Name[..^".unisonhost.json".Length]
                    : Path.GetFileNameWithoutExtension(file.Name);
                string name = info?.Name is { Length: > 0 } given ? given.Trim() : fallbackName.Trim();
                if (info is null || name.Length == 0)
                {
                    skipped.Add(file.Name);
                    continue;
                }
                parsed.Add(
                    new LabComputer(
                        name,
                        info.Address?.Trim(),
                        DirectHost: true,
                        HostKey: info.Key?.Trim(),
                        HostFingerprint: info.Fingerprint?.Trim()
                    )
                );
            }
            catch (Exception exception) when (exception is IOException or JsonException)
            {
                skipped.Add(file.Name);
            }
        }
        if (parsed.Count == 0)
        {
            Main.Say(UiText.NoValidUnisonhostJsonFilesWereSelected);
            return;
        }
        int imported = 0;
        await Main.TryAsync(async client =>
        {
            foreach (LabComputer computer in parsed)
            {
                await client.Server.SetLabComputerAsync(null, computer);
                imported++;
            }
            await RefreshAsync(client);
        });
        if (imported > 0)
            Main.Say(
                skipped.Count > 0 ? (UiText.Spanish ? $"Equipos importados: {imported} (omitidos: {skipped.Count})." : $"Imported {imported} computer(s) ({skipped.Count} skipped).") : (UiText.Spanish ? $"Equipos importados: {imported}." : $"Imported {imported} computer(s).")
            );
    }

    /// <summary>Opens the form to change the computer chosen.</summary>
    [RelayCommand]
    public void EditChosen()
    {
        if (Chosen is { IsConnected: true } card)
            Form = new LabComputerForm(this, _labs.GetValueOrDefault(card.Name) ?? new LabComputer(card.Name));
    }

    /// <summary>Closes the form.</summary>
    internal void CloseForm() => Form = null;

    /// <summary>Saves the computer of a form, and shows it.</summary>
    internal async Task SaveAsync(LabComputerForm form)
    {
        LabComputer computer = form.Computer();
        if (!await Main.TryAsync(client => client.Server.SetLabComputerAsync(form.Replacing, computer)))
            return;
        Main.Say(form.IsNew ? (UiText.Spanish ? $"Se ha añadido {computer.Name}." : $"{computer.Name} was added.") : (UiText.Spanish ? $"Se ha guardado {computer.Name}." : $"{computer.Name} was saved."));
        Form = null;
        await Main.TryAsync(async client =>
        {
            await RefreshAsync(client);
            if (Connected.FirstOrDefault(each => string.Equals(each.Name, computer.Name, StringComparison.OrdinalIgnoreCase)) is { } card)
                Choose(card);
        });
    }

    /// <summary>Removes the computer chosen from the server, after a second press.</summary>
    /// <returns>A task representing removal of the selected computer.</returns>
    [RelayCommand]
    public async Task RemoveChosenAsync()
    {
        if (Chosen is not { IsConnected: true } card)
            return;
        if (!ConfirmingRemove)
        {
            ConfirmingRemove = true;
            return;
        }
        ConfirmingRemove = false;
        if (await Main.TryAsync(client => client.Server.RemoveLabComputerAsync(card.Name)))
            Main.Say((UiText.Spanish ? $"Se ha quitado {card.Name}." : $"{card.Name} was removed."));
        await Main.RefreshAsync();
    }

    partial void OnKeepChanged(bool value) => Hours = value ? 24 : 2;

    /// <summary>The system of a pool's machines, as people know it: "Windows 11"; "Virtual machine" when it is not known.</summary>
    internal string SystemOf(string? pool) =>
        Pools.FirstOrDefault(each => each.Pool.Name == pool) is { Os: { Length: > 0 } os } ? os : UiText.VirtualMachine;

    /// <summary>Shows a computer below.</summary>
    /// <param name="card">Computer to select.</param>
    public void Choose(ComputerCard card)
    {
        if (Chosen is { } before)
            before.Chosen = false;
        Chosen = card;
        card.Chosen = true;
        ConfirmingRelease = false;
        ConfirmingRemove = false;
        if (Form is { IsNew: false })
            Form = null;
        ShowChosen();
    }

    private void ShowChosen()
    {
        ComputerCard? card = Chosen;
        Screen = card is { Live: true } ? new ScreenViewModel(Main, card.Name) : null;
        Monitor = card is { Live: true } or { IsThis: true } ? new MonitorViewModel(card.Name) : null;
    }

    /// <summary>Starts a machine from a pool for the person signed in, and shows it once ready.</summary>
    internal async Task GetAsync(PoolCard pool)
    {
        Getting = true;
        Main.Say(UiText.Spanish ? $"Iniciando una máquina virtual con {pool.Os}… Estará lista en un minuto aproximadamente." : $"Starting a {pool.Os} machine… it is ready in about a minute.");
        await Main.TryAsync(async client =>
        {
            ServerComputer got = await client.Server.GetComputerAsync(pool.Pool.Name, pool.Keep, (double)pool.Hours, pool.Size());
            Main.Say(UiText.Spanish ? $"Ya puedes usar {got.Name} hasta el {got.Until?.LocalDateTime:dd MMM HH:mm}." : $"{got.Name} is ready until {got.Until?.LocalDateTime:dd MMM HH:mm}.");
            await RefreshAsync(client);
            if (Machines.FirstOrDefault(each => each.Name == got.Name) is { } card)
                Choose(card);
        });
        Getting = false;
    }

    /// <summary>Gives back the machine chosen, after a second press: it is thrown away.</summary>
    /// <returns>A task representing the release request.</returns>
    [RelayCommand]
    public async Task ReleaseAsync()
    {
        if (Chosen is not { Held: true } card)
            return;
        if (!ConfirmingRelease)
        {
            ConfirmingRelease = true;
            return;
        }
        ConfirmingRelease = false;
        if (await Main.TryAsync(client => client.Server.ReleaseComputerAsync(card.Name)))
            Main.Say((UiText.Spanish ? $"Se ha liberado y eliminado la máquina virtual «{card.Name}»." : $"{card.Name} was given back and thrown away."));
        await Main.RefreshAsync();
    }

    /// <summary>Gives the machine chosen more time: the hours set from now.</summary>
    /// <returns>A task representing the lease extension request.</returns>
    [RelayCommand]
    public async Task ExtendAsync()
    {
        if (Chosen is { Held: true } card && await Main.TryAsync(client => client.Server.ExtendComputerAsync(card.Name, (double)Hours)))
            Main.Say(UiText.Spanish ? $"Se ha ampliado la reserva de {card.Name} en {Hours:0.##} h." : $"{card.Name} is yours for {Hours:0.##} hours more.");
        await Main.RefreshAsync();
    }

    /// <inheritdoc/>
    public override async Task RefreshAsync(ServerClient client)
    {
        OnPropertyChanged(nameof(CanGet));
        OnPropertyChanged(nameof(CanManage));
        // Independent: asked for together.
        Task<ServerInfo> asking = client.Server.InfoAsync();
        IReadOnlyList<ServerComputer> computers = await client.Server.ComputersAsync();
        ServerInfo info = await asking;
        _labs = CanManage
            ? (await client.Server.LabComputersAsync()).ToDictionary(each => each.Name, StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase);

        // Keep the cards that still stand, so a card chosen stays chosen and its desktop keeps streaming.
        ComputerCard? chosenBefore = Chosen;
        bool chosenChanged = false;
        void Merge(ObservableCollection<ComputerCard> cards, IEnumerable<ServerComputer> now)
        {
            List<ServerComputer> list = [.. now];
            foreach (ComputerCard gone in cards.Where(card => list.All(each => each.Name != card.Name)).ToList())
            {
                cards.Remove(gone);
                if (gone == Chosen)
                    Chosen = null;
            }
            foreach (ServerComputer computer in list)
            {
                if (cards.FirstOrDefault(card => card.Name == computer.Name) is { } card)
                {
                    bool wasLive = card.Live;
                    if (card.Update(computer) && card == Chosen && wasLive != card.Live)
                        chosenChanged = true;
                }
                else
                    cards.Add(new ComputerCard(this, computer));
            }
        }
        Merge(Machines, computers.Where(each => each.Kind == "vm"));
        Merge(Connected, computers.Where(each => each.Kind == "lab"));
        if (computers.FirstOrDefault(each => each.Kind == "this") is { } own)
        {
            if (ThisComputer is null)
                ThisComputer = new ComputerCard(this, own);
            else if (ThisComputer.Update(own) && ThisComputer == Chosen)
                chosenChanged = true;
        }
        else
        {
            if (ThisComputer == Chosen)
                Chosen = null;
            ThisComputer = null;
        }

        foreach (PoolCard gone in Pools.Where(card => info.Pools.All(each => each.Name != card.Pool.Name)).ToList())
            Pools.Remove(gone);
        foreach (ServerPool pool in info.Pools)
        {
            if (Pools.FirstOrDefault(card => card.Pool.Name == pool.Name) is { } card)
                card.Update(pool);
            else
                Pools.Add(new PoolCard(this, pool));
        }

        int available = computers.Count(each => each.State == "available");
        int inRun = computers.Count(each => each.State == "in run");
        int held = computers.Count(each => each.State is "in use" or "kept");
        Summary = string.Join(
            " · ",
            new[] { UiText.Spanish ? $"Disponibles: {available}" : $"{available} available", inRun > 0 ? (UiText.Spanish ? $"{inRun} en ejecución" : $"{inRun} in runs") : null, held > 0 ? (UiText.Spanish ? $"Reservas manuales: {held}" : $"{held} got by hand") : null }.Where(part =>
                part is not null
            )
        );

        if (Chosen is null && Form is { IsNew: false })
            Form = null;
        if (!CanManage)
            Form = null;
        foreach (ComputerCard card in Connected)
            card.Destination = DestinationOf(card.Name);
        if (Chosen != chosenBefore || chosenChanged)
            ShowChosen();
        if (Screen is not null)
            await Screen.RefreshAsync(client);
        if (Monitor is not null)
            await Monitor.RefreshAsync(client);
    }
}
