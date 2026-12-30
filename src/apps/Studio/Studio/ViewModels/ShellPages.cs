using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Studio.Theme;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A theme to pick, with its colours for the preview.</summary>
public sealed partial class ThemeChoice(SettingsViewModel settings, string id, string name, Palette palette) : ObservableObject
{
    /// <summary>Its id.</summary>
    public string Id { get; } = id;

    /// <summary>Its name.</summary>
    public string Name { get; } = name;

    /// <summary>Its name, as it is read aloud or by an automation endpoint.</summary>
    public override string ToString() => Name;

    /// <summary>Behind everything.</summary>
    public IBrush Canvas { get; } = SolidColorBrush.Parse(palette.Canvas);

    /// <summary>Cards.</summary>
    public IBrush Panel { get; } = SolidColorBrush.Parse(palette.Panel);

    /// <summary>Text.</summary>
    public IBrush Ink { get; } = SolidColorBrush.Parse(palette.Ink);

    /// <summary>Secondary text.</summary>
    public IBrush Muted { get; } = SolidColorBrush.Parse(palette.Muted);

    /// <summary>The accent.</summary>
    public IBrush Accent { get; } = SolidColorBrush.Parse(palette.Accent);

    /// <summary>Passed.</summary>
    public IBrush Pass { get; } = SolidColorBrush.Parse(palette.Pass);

    /// <summary>Whether it is the theme used.</summary>
    [ObservableProperty]
    public partial bool Chosen { get; set; }

    partial void OnChosenChanged(bool value)
    {
        if (value)
            settings.Main.Theme = Id;
    }
}

/// <summary>A command and its shortcut, to change.</summary>
public sealed partial class ShortcutRow(SettingsViewModel settings, string id, string title) : ObservableObject
{
    /// <summary>The command.</summary>
    public string Id { get; } = id;

    /// <summary>What it does.</summary>
    public string Title { get; } = title;

    /// <summary>Its shortcut, as people read it.</summary>
    public string Gesture =>
        settings.Recording == this ? UiText.PressKeysPrompt
        : Shortcuts.Show(settings.Main.Shortcuts.For(Id)) is { Length: > 0 } shown ? shown
        : "None";

    /// <summary>Whether it differs from the default.</summary>
    public bool Changed => settings.Main.Shortcuts.For(Id) != Shortcuts.Defaults.GetValueOrDefault(Id, "");

    /// <summary>Waits for the keys of a new shortcut.</summary>
    [RelayCommand]
    public void Change() => settings.StartRecording(this);

    /// <summary>Goes back to the default.</summary>
    [RelayCommand]
    public void Reset()
    {
        settings.Main.Shortcuts.Set(Id, null);
        settings.RefreshShortcuts();
    }

    /// <summary>Leaves the command without a shortcut.</summary>
    [RelayCommand]
    public void Clear()
    {
        settings.Main.Shortcuts.Set(Id, "");
        settings.RefreshShortcuts();
    }

    /// <summary>Tells the view the shortcut changed.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(Gesture));
        OnPropertyChanged(nameof(Changed));
    }
}

/// <summary>Settings: how the Studio looks, its shortcuts, the account signed in, and what it is.</summary>
public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly int _initialLanguage;
    private bool _languageReady;

    /// <summary>System default, English or Spanish, in display order.</summary>
    public IReadOnlyList<string> Languages { get; } = [UiText.MatchTheSystem, "English", "Español"];

    /// <summary>The language preference used at the next startup.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LanguageChanged))]
    public partial int LanguageIndex { get; set; }

    /// <summary>Whether restarting Studio would apply a different language preference.</summary>
    public bool LanguageChanged => LanguageIndex != _initialLanguage;

    partial void OnLanguageIndexChanged(int value)
    {
        if (value is >= 0 and <= 2 && _languageReady)
            Main.Store.Set("language", value switch { 1 => "en", 2 => "es", _ => "system" });
    }

    /// <summary>Makes the page.</summary>
    public SettingsViewModel(MainViewModel main)
        : base(main)
    {
        _initialLanguage = main.Store.Get("language") switch { "en" => 1, "es" => 2, _ => 0 };
        LanguageIndex = _initialLanguage;
        _languageReady = true;
        ThemeChoices =
        [
            new(this, Themes.System, UiText.MatchTheSystem, Themes.Resolve(Themes.System)),
            .. Themes.All.Select(palette => new ThemeChoice(this, palette.Id, palette.Name, palette)),
        ];
        ShortcutRows =
        [
            new(this, "palette", UiText.CommandPalette),
            new(this, "go:home", UiText.GoToHome),
            new(this, "go:run", UiText.GoToWorkbench),
            new(this, "go:tests", UiText.GoToSuites),
            new(this, "go:results", UiText.GoToHistory),
            new(this, "go:computers", UiText.GoToComputers),
            new(this, "go:admin", UiText.GoToAdmin),
            new(this, "go:settings", UiText.GoToSettings),
            new(this, "servers", UiText.ManageServers),
            new(this, "sidebar", UiText.FoldOrUnfoldTheSidebar),
            new(this, "refresh", UiText.ConnectAgain),
            new(this, "help", UiText.Help),
        ];
    }

    /// <inheritdoc/>
    public override bool WorksOffline => true;

    /// <summary>The part shown: appearance, shortcuts, account or about.</summary>
    [ObservableProperty]
    public partial string Section { get; set; } = "appearance";

    /// <summary>The themes.</summary>
    public IReadOnlyList<ThemeChoice> ThemeChoices { get; }

    /// <summary>Selectable VS Code TextMate syntax themes for code viewers.</summary>
    public IReadOnlyList<CodeThemeOption> CodeThemeChoices => SyntaxThemes.All;

    /// <summary>The active syntax theme for code viewers.</summary>
    public CodeThemeOption SelectedCodeTheme
    {
        get => SyntaxThemes.All.FirstOrDefault(each => each.Id == SyntaxThemes.CurrentId) ?? SyntaxThemes.All[0];
        set
        {
            if (value is null || value.Id == SyntaxThemes.CurrentId)
                return;
            Main.Store.Set(SyntaxThemes.SettingsKey, value.Id);
            SyntaxThemes.Apply(value.Id);
            OnPropertyChanged();
        }
    }

    /// <summary>Whether the Studio is drawn by the graphics card from its next start, rather than the processor.</summary>
    public bool DrawsWithGraphicsCard
    {
        get => Main.Store.Get(IStudioPlatform.DrawingKey) != "cpu";
        set
        {
            if (value == DrawsWithGraphicsCard)
                return;
            Main.Store.Set(IStudioPlatform.DrawingKey, value ? "gpu" : "cpu");
            OnPropertyChanged();
            DrawingChanged = true;
        }
    }

    /// <summary>Whether the drawing was changed since the Studio started: it applies when it starts again.</summary>
    [ObservableProperty]
    public partial bool DrawingChanged { get; private set; }

    /// <summary>The commands and their shortcuts.</summary>
    public IReadOnlyList<ShortcutRow> ShortcutRows { get; }

    /// <summary>The command waiting for the keys of its new shortcut.</summary>
    public ShortcutRow? Recording { get; private set; }

    /// <summary>The Studio's version.</summary>
    public string Version { get; } =
        typeof(SettingsViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "";

    /// <summary>Starts waiting for a new shortcut's keys.</summary>
    /// <param name="row">Command whose keyboard shortcut is being changed.</param>
    public void StartRecording(ShortcutRow row)
    {
        ShortcutRow? before = Recording;
        Recording = row;
        before?.Refresh();
        row.Refresh();
    }

    /// <summary>Takes a shortcut pressed as the one being recorded; Escape stops without changing it. True when used.</summary>
    /// <param name="gesture">Keyboard gesture in Studio shortcut notation.</param>
    /// <returns>True when the gesture was handled by shortcut recording.</returns>
    public bool Record(string gesture)
    {
        if (Recording is not { } row)
            return false;
        if (gesture == "Escape")
        {
            Recording = null;
            row.Refresh();
            return true;
        }
        Main.Shortcuts.Set(row.Id, gesture);
        Recording = null;
        RefreshShortcuts();
        return true;
    }

    /// <summary>Shows every shortcut again.</summary>
    public void RefreshShortcuts()
    {
        foreach (ShortcutRow row in ShortcutRows)
            row.Refresh();
        foreach (NavItem item in Main.Nav)
            item.Refresh();
    }

    /// <summary>Shows a part of the settings.</summary>
    /// <param name="section">Identifier of the section to display.</param>
    [RelayCommand]
    public void ShowSection(string section) => Section = section;

    /// <summary>Chooses which runs the Studio tells about: one of <see cref="NotifyRuns"/>.</summary>
    /// <param name="runs">Scope of run notifications.</param>
    [RelayCommand]
    public void Notify(string runs) => Main.NotifyAbout = runs;

    /// <summary>The role of the person signed in, and what it may do.</summary>
    public string RoleText
    {
        get
        {
            if (Main.Info is not { } info)
                return "";
            var role = new RoleChoice(info.Role);
            return $"{role.Name}: {role.Description}";
        }
    }

    /// <summary>Whether the person has a password on the server shown: signed in to a shared one.</summary>
    public bool HasPassword => Main.Info is { Local: false, User: not "guest" };

    /// <summary>The password the person has now.</summary>
    [ObservableProperty]
    public partial string CurrentPassword { get; set; } = "";

    /// <summary>The new password.</summary>
    [ObservableProperty]
    public partial string NextPassword { get; set; } = "";

    /// <summary>The new password again.</summary>
    [ObservableProperty]
    public partial string RepeatPassword { get; set; } = "";

    /// <summary>Changes the person's own password.</summary>
    /// <returns>A task representing the password change request.</returns>
    [RelayCommand]
    public async Task ChangePasswordAsync()
    {
        if (NextPassword != RepeatPassword)
        {
            Main.Say(UiText.TheNewPasswordsDiffer, error: true);
            return;
        }
        if (await Main.TryAsync(client => client.Server.ChangePasswordAsync(CurrentPassword, NextPassword)))
        {
            Main.Say(UiText.YourPasswordIsChanged);
            CurrentPassword = NextPassword = RepeatPassword = "";
        }
    }

    /// <inheritdoc/>
    public override Task RefreshAsync(ServerClient client) => RefreshOfflineAsync();

    /// <inheritdoc/>
    public override Task RefreshOfflineAsync()
    {
        foreach (ThemeChoice choice in ThemeChoices)
            choice.Chosen = choice.Id == Main.Theme;
        OnPropertyChanged(nameof(RoleText));
        OnPropertyChanged(nameof(HasPassword));
        return Task.CompletedTask;
    }
}

/// <summary>A server known, as the servers page lists it.</summary>
public sealed class ServerRow(ServersViewModel page, SavedServer server)
{
    /// <summary>The server.</summary>
    public SavedServer Server { get; } = server;

    /// <summary>Whether it is the one shown.</summary>
    public bool IsCurrent => page.Main.Current == Server;

    /// <summary>Whether the Studio is connected to it now.</summary>
    public bool Connected => IsCurrent && page.Main.Connected;

    /// <summary>Its state in a few words.</summary>
    public string State => IsCurrent ? page.Main.ConnectionText : "";

    /// <summary>Whether it can be changed or forgotten: this computer's own server cannot.</summary>
    public bool Editable => !Server.IsLocal;

    /// <summary>Whether its certificate is trusted by fingerprint.</summary>
    public bool Trusted => Server.Fingerprint is not null;
}

/// <summary>Servers: every server the Studio knows, to switch to, change, forget or add.</summary>
public sealed partial class ServersViewModel(MainViewModel main) : PageViewModel(main)
{
    /// <summary>The servers.</summary>
    public ObservableCollection<ServerRow> Rows { get; } = [];

    /// <inheritdoc/>
    public override bool WorksOffline => true;

    /// <summary>Shows a server's areas.</summary>
    /// <param name="row">Saved server selected in the list.</param>
    [RelayCommand]
    public void Open(ServerRow row)
    {
        Main.Current = row.Server;
        Main.Go("home");
    }

    /// <summary>Changes a server's name, address or who signs in.</summary>
    /// <param name="row">Saved server selected in the list.</param>
    [RelayCommand]
    public void Edit(ServerRow row) => Main.OpenEditServer(row.Server);

    /// <summary>Forgets a server.</summary>
    /// <param name="row">Saved server selected in the list.</param>
    [RelayCommand]
    public void Forget(ServerRow row)
    {
        Main.ForgetServer(row.Server);
        _ = RefreshOfflineAsync();
    }

    /// <inheritdoc/>
    public override Task RefreshAsync(ServerClient client) => RefreshOfflineAsync();

    /// <inheritdoc/>
    public override Task RefreshOfflineAsync()
    {
        Rows.Clear();
        foreach (SavedServer server in Main.Servers)
            Rows.Add(new ServerRow(this, server));
        ShowFound();
        return Task.CompletedTask;
    }

    // ---- Servers on the local network -----------------------------------------------------------------------------

    /// <summary>Whether this platform can hear servers announce themselves: not a browser.</summary>
    public bool CanLook => Desktops.Supported;

    /// <summary>Whether the Studio listens for servers on the network.</summary>
    [ObservableProperty]
    public partial bool Looking { get; private set; }

    /// <summary>The servers heard, not yet known to the Studio.</summary>
    public ObservableCollection<FoundServer> Found { get; } = [];

    private ServerFinder? _finder;

    /// <summary>Starts or stops listening for servers announcing themselves on the local network.</summary>
    [RelayCommand]
    public void Look()
    {
        if (!CanLook)
            return;
        if (_finder is not null)
        {
            _finder.Dispose();
            _finder = null;
            Looking = false;
            Found.Clear();
            return;
        }
        try
        {
            _finder = StartFinder();
            Looking = true;
        }
        catch (System.Net.Sockets.SocketException exception)
        {
            Main.Say((UiText.Spanish ? $"Studio no puede escuchar en la red: {exception.Message}" : $"The Studio cannot listen on the network: {exception.Message}"), error: true);
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("browser")]
    private ServerFinder StartFinder()
    {
        ServerFinder finder = new();
        finder.Heard += _ => Avalonia.Threading.Dispatcher.UIThread.Post(ShowFound);
        return finder;
    }

    private void ShowFound()
    {
        if (_finder is null)
            return;
        Found.Set(_finder.Found.Where(found => Main.Servers.All(known => known.Address != found.Address)));
    }

    /// <summary>Opens the dialog to add a server heard on the network.</summary>
    /// <param name="found">Server advertised on the local network.</param>
    [RelayCommand]
    public void Add(FoundServer found) => Main.OpenAddFound(found);
}
