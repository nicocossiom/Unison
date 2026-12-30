using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A role to pick, with what it may do.</summary>
/// <param name="Id">The role.</param>
public sealed record RoleChoice(string Id)
{
    /// <summary>Every role, from the one that may do most.</summary>
    public static IReadOnlyList<RoleChoice> All { get; } = [.. Roles.All.Select(role => new RoleChoice(role))];

    /// <summary>Its name, as people read it.</summary>
    public string Name => UiText.Spanish ? Id switch
    {
        Roles.Admin => "Administrador",
        Roles.Tester => "Tester",
        Roles.Viewer => "Observador",
        _ => Id,
    } : char.ToUpperInvariant(Id[0]) + Id[1..];

    /// <summary>What it may do.</summary>
    public string Description => !UiText.Spanish ? Roles.Describe(Id) : Id switch
    {
        Roles.Admin => "Gestiona el servidor, los usuarios, los equipos y los grupos de máquinas virtuales. También tiene todos los permisos del rol Tester.",
        Roles.Tester => "Puede ejecutar pruebas, añadir suites y configuraciones, reservar máquinas virtuales y controlar equipos a distancia.",
        Roles.Viewer => "Puede ver ejecuciones, resultados y escritorios sin modificar nada.",
        _ => "Sin permisos.",
    };

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>A person of the server, as the Server page lists them.</summary>
public sealed partial class PersonRow : ObservableObject
{
    private readonly AdminViewModel _page;
    private bool _loading;

    /// <summary>Makes the row.</summary>
    public PersonRow(AdminViewModel page, ServerUser user)
    {
        _page = page;
        User = user;
        _loading = true;
        Role = RoleChoice.All.FirstOrDefault(each => each.Id == user.Role) ?? RoleChoice.All[^1];
        _loading = false;
    }

    /// <summary>The person, as the server says.</summary>
    public ServerUser User { get; }

    /// <summary>Their name.</summary>
    public string Name => User.Name;

    /// <summary>Their initial, for the avatar.</summary>
    public string Initial => Name[..1].ToUpperInvariant();

    /// <summary>Whether they are connected now.</summary>
    public bool Online => User.Online;

    /// <summary>Whether it is the person signed in.</summary>
    public bool IsMe => string.Equals(Name, _page.Main.Info?.User, StringComparison.OrdinalIgnoreCase);

    /// <summary>Where they are connected from, or when they last signed in.</summary>
    public string Seen => SeenOf(User);

    private static string SeenOf(ServerUser user) =>
        user.Connections is { Count: > 0 } connections
            ? UiText.Spanish
                ? $"Sesión iniciada a las {connections.Min(each => each.Since).LocalDateTime:HH:mm} · Origen: {string.Join(", ", connections.Select(each => each.From.Split(':')[0]).Distinct())}"
                : $"Connected from {string.Join(", ", connections.Select(each => each.From.Split(':')[0]).Distinct())} since {connections.Min(each => each.Since).LocalDateTime:HH:mm}"
        : user.LastSeen is { } last ? (UiText.Spanish ? $"Último acceso: {last.LocalDateTime:dd MMM HH:mm}" : $"Last signed in {last.LocalDateTime:dd MMM HH:mm}")
        : UiText.NeverSignedIn;

    /// <summary>Their role; changing it changes it on the server at once.</summary>
    [ObservableProperty]
    public partial RoleChoice Role { get; set; }

    partial void OnRoleChanged(RoleChoice value)
    {
        if (!_loading && value.Id != User.Role)
            _ = _page.SetRoleAsync(this, value.Id);
    }

    /// <summary>Puts the person in the form, to give them a new password.</summary>
    [RelayCommand]
    public void NewPassword() => _page.EditPassword(this);

    /// <summary>The same person in the same state.</summary>
    /// <param name="other">Value to compare with the current row.</param>
    /// <returns>True when the account, role and activity are unchanged.</returns>
    public bool Same(ServerUser other) => User.Name == other.Name && User.Role == other.Role && Seen == SeenOf(other);
}

/// <summary>The server's own area, for its admins: its people and their roles, its settings, its virtual machines.</summary>
public sealed partial class AdminViewModel(MainViewModel main) : PageViewModel(main)
{
    /// <summary>The part shown: people, machines or settings.</summary>
    [ObservableProperty]
    public partial string Section { get; set; } = "people";

    /// <summary>Shows a part.</summary>
    /// <param name="section">Identifier of the section to display.</param>
    [RelayCommand]
    public void ShowSection(string section) => Section = section;

    // ---- People -------------------------------------------------------------------------------------------------------

    /// <summary>The people who may sign in.</summary>
    public ObservableCollection<PersonRow> People { get; } = [];

    /// <summary>How many of them are connected now, in words.</summary>
    public string Connected =>
        People.Count(person => person.Online) is var online and > 0 ? (UiText.Spanish ? $"Conectados ahora: {online}" : $"{online} connected now") : UiText.Spanish ? "No hay nadie más conectado" : "Nobody else is connected";

    /// <summary>The roles to pick from.</summary>
    public IReadOnlyList<RoleChoice> RoleChoices => RoleChoice.All;

    /// <summary>The name of a person to add, or whose password to change.</summary>
    [ObservableProperty]
    public partial string NewName { get; set; } = "";

    /// <summary>Their password.</summary>
    [ObservableProperty]
    public partial string NewPassword { get; set; } = "";

    /// <summary>Their role.</summary>
    [ObservableProperty]
    public partial RoleChoice NewRole { get; set; } = RoleChoice.All.First(each => each.Id == Roles.Tester);

    /// <summary>Whether the form changes the password of someone known, rather than adding someone.</summary>
    [ObservableProperty]
    public partial bool ChangingPassword { get; private set; }

    /// <summary>A person whose removal waits to be confirmed.</summary>
    [ObservableProperty]
    public partial PersonRow? Removing { get; private set; }

    /// <summary>Puts a person in the form, to give them a new password.</summary>
    /// <param name="person">Account selected in the administration view.</param>
    public void EditPassword(PersonRow person)
    {
        NewName = person.Name;
        NewRole = person.Role;
        NewPassword = "";
        ChangingPassword = true;
    }

    /// <summary>Empties the form, to add someone.</summary>
    [RelayCommand]
    public void ClearForm()
    {
        NewName = "";
        NewPassword = "";
        NewRole = RoleChoice.All.First(each => each.Id == Roles.Tester);
        ChangingPassword = false;
    }

    /// <summary>Adds the person, or gives them a new password.</summary>
    /// <returns>A task that completes after saving the account or password.</returns>
    [RelayCommand]
    public async Task SaveUserAsync()
    {
        string name = NewName.Trim();
        if (await Main.TryAsync(client => client.Server.SetUserAsync(name, NewPassword, NewRole.Id)))
        {
            Main.Say(ChangingPassword ? (UiText.Spanish ? $"Se ha cambiado la contraseña de {name}." : $"{name} has a new password.") : (UiText.Spanish ? $"{name} ya puede iniciar sesión con el rol {NewRole.Name}." : $"{name} can sign in now, as a {NewRole.Id}."));
            ClearForm();
        }
        await Main.RefreshAsync();
    }

    /// <summary>Changes a person's role on the server.</summary>
    internal async Task SetRoleAsync(PersonRow person, string role)
    {
        if (await Main.TryAsync(client => client.Server.SetUserAsync(person.Name, null, role)))
            Main.Say(UiText.Spanish ? $"Se ha asignado el rol {new RoleChoice(role).Name} a {person.Name}." : $"{person.Name} is now a {role}.");
        await Main.RefreshAsync();
    }

    /// <summary>Asks to remove a person; a second press removes them.</summary>
    /// <param name="person">Account selected in the administration view.</param>
    /// <returns>A task that completes after processing the removal request.</returns>
    [RelayCommand]
    public async Task RemoveAsync(PersonRow person)
    {
        if (Removing != person)
        {
            Removing = person;
            return;
        }
        Removing = null;
        if (await Main.TryAsync(client => client.Server.RemoveUserAsync(person.Name)))
            Main.Say((UiText.Spanish ? $"Se ha eliminado la cuenta de {person.Name} y se cerrarán sus sesiones." : $"{person.Name} was removed: their connections end."));
        await Main.RefreshAsync();
    }

    // ---- Settings -----------------------------------------------------------------------------------------------------

    /// <summary>The server's configuration, as forms or JSON text.</summary>
    public SettingsForm Settings { get; } = new(main);

    private ServerClient? _settingsOf;

    /// <inheritdoc/>
    public override async Task RefreshAsync(ServerClient client)
    {
        if (Main.Info?.Admin != true)
            return;
        // A local server has no one to sign in.
        IReadOnlyList<ServerUser> users = Main.Info.Local ? [] : await client.Server.UsersAsync();
        if (users.Count != People.Count || users.Where((user, at) => !People[at].Same(user)).Any())
        {
            People.Clear();
            foreach (ServerUser user in users)
                People.Add(new PersonRow(this, user));
            OnPropertyChanged(nameof(Connected));
        }
        if (!ReferenceEquals(client, _settingsOf))
        {
            _settingsOf = client;
            await Settings.LoadAsync(client);
        }
    }
}
