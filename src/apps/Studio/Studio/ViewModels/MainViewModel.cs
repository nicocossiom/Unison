using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Studio.Theme;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A server the Studio knows.</summary>
/// <param name="Name">What the Studio calls it.</param>
/// <param name="Address">Its address and port; empty for the server on the Studio's own computer.</param>
/// <param name="User">Who signs in to it.</param>
/// <param name="Fingerprint">Its certificate's fingerprint, once trusted.</param>
public sealed record SavedServer(string Name, string Address, string? User = null, string? Fingerprint = null)
{
    /// <summary>Whether it is the server on the Studio's own computer.</summary>
    public bool IsLocal => Address.Length == 0;

    /// <summary>The localized local server label or the name provided by the user.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName => IsLocal ? UiText.ThisComputer : Name;

    /// <summary>Where it is, as people read it.</summary>
    public string Where =>
        IsLocal ? UiText.OnThisComputer
        : User is null ? Address
        : $"{User} @ {Address}";

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>An area in the navigation.</summary>
public sealed partial class NavItem(
    MainViewModel main,
    string id,
    string label,
    string icon,
    PageViewModel page,
    bool primary,
    bool adminOnly = false
) : ObservableObject
{
    /// <summary>Its key.</summary>
    public string Id { get; } = id;

    /// <summary>Its name.</summary>
    public string Label { get; } = label;

    /// <summary>Short label for the phone navigation bar.</summary>
    public string CompactLabel => UiText.Spanish && Id == "run" ? "Ejecutar" : Label;

    /// <summary>Its icon resource key.</summary>
    public string Icon { get; } = "Icon." + icon;

    /// <summary>What it shows.</summary>
    public PageViewModel Page { get; } = page;

    /// <summary>Whether it always has a place in a phone's bottom bar; the others are under More.</summary>
    public bool Primary { get; } = primary;

    /// <summary>Whether only the server's admins see it.</summary>
    public bool AdminOnly { get; } = adminOnly;

    /// <summary>Whether it is the area shown.</summary>
    [ObservableProperty]
    public partial bool Current { get; set; }

    /// <summary>Whether the person signed in may see it.</summary>
    [ObservableProperty]
    public partial bool Shown { get; set; } = !adminOnly;

    /// <summary>Its shortcut, as people read it.</summary>
    public string Gesture => Shortcuts.Show(main.Shortcuts.For("go:" + Id));

    /// <summary>Its shortcut's last key alone ("1" of Ctrl+1), shown beside it while the modifier is held.</summary>
    public string Key => Gesture.Split('+')[^1];

    partial void OnCurrentChanged(bool value)
    {
        if (value)
            main.Go(Id);
    }

    /// <summary>Tells the view the shortcut may have changed.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(Gesture));
        OnPropertyChanged(nameof(Key));
    }
}

/// <summary>
/// The Studio: the servers it knows, the one it is connected to, its areas, and the shell around them (navigation,
/// command palette, shortcuts, theme, help).
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private const string ServersKey = "servers";
    private const string LastKey = "last-server";
    private const string ThemeKey = "theme";
    private const string SidebarKey = "sidebar-collapsed";
    private const string SlotKey = "phone-slot";

    private readonly IStudioPlatform _platform;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _refreshing;

    /// <summary>Makes the Studio for a platform.</summary>
    public MainViewModel(IStudioPlatform platform)
    {
        _platform = platform;
        Shortcuts = new Shortcuts(platform.Settings);
        Desktops = new Desktops(this);
        Home = new HomeViewModel(this);
        Run = new RunViewModel(this);
        Tests = new TestsViewModel(this);
        Results = new ResultsViewModel(this);
        Computers = new ComputersViewModel(this);
        Apps = new AppsViewModel(this);
        Admin = new AdminViewModel(this);
        Settings = new SettingsViewModel(this);
        Updates = new UpdatesViewModel(this, platform.Updater);
        ServerList = new ServersViewModel(this);
        ProjectSuite = platform.SuiteBuilder is { } builder ? new ProjectSuiteViewModel(this, builder) : null;
        Nav =
        [
            new(this, "home", UiText.Home, "Home", Home, true),
            new(this, "run", UiText.Workbench, "Run", Run, true),
            new(this, "tests", UiText.Suites, "Tests", Tests, false),
            new(this, "results", UiText.History, "Results", Results, true),
            new(this, "computers", UiText.Computers, "Computers", Computers, false),
            new(this, "apps", "Inspector", "Code", Apps, false),
            new(this, "admin", UiText.Admin, "Admin", Admin, false, adminOnly: true),
        ];
        _pages =
        [
            new(this, "servers", UiText.Servers, "Server", ServerList, false),
            new(this, "settings", UiText.Settings, "Settings", Settings, false),
        ];
        _slot =
            AllItems.FirstOrDefault(item => !item.Primary && item.Id == platform.Settings.Get(SlotKey))
            ?? Nav.First(item => item.Id == "computers");
        _theme = platform.Settings.Get(ThemeKey) ?? Themes.System;
        SyntaxThemes.Apply(platform.Settings.Get(SyntaxThemes.SettingsKey));
        SidebarCollapsed = platform.Settings.Get(SidebarKey) == "true";
        _refresh.Tick += async (_, _) => await RefreshAsync();
        Servers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasOtherServers));
    }

    /// <summary>Updating the Studio from where its updates are kept.</summary>
    public UpdatesViewModel Updates { get; }

    /// <summary>Settings kept between starts.</summary>
    public ISettings Store => _platform.Settings;

    /// <summary>Whether the Studio can be drawn by the graphics card here.</summary>
    public bool ChoosesDrawing => _platform.ChoosesDrawing;

    /// <summary>Whether the Studio can run a server on its own computer.</summary>
    public bool CanRunLocally => _platform.LocalServer is not null;

    /// <summary>Short rendering badge for the desktop status bar.</summary>
    public string DrawingBadge =>
        !_platform.ChoosesDrawing ? ""
        : _platform.Settings.Get(IStudioPlatform.DrawingKey) == "cpu" ? "CPU"
        : "GPU";

    // ---- Confirmation dialog ----------------------------------------------------------------------------------------

    private Func<Task>? _confirmAction;

    [ObservableProperty]
    public partial bool ConfirmOpen { get; private set; }

    [ObservableProperty]
    public partial string ConfirmTitle { get; private set; } = "";

    [ObservableProperty]
    public partial string ConfirmMessage { get; private set; } = "";

    [ObservableProperty]
    public partial string ConfirmActionText { get; private set; } = "Confirm";

    [ObservableProperty]
    public partial bool ConfirmDanger { get; private set; }

    /// <summary>Opens a modal confirmation dialog before executing a destructive or archive action.</summary>
    /// <param name="title">Dialog heading.</param>
    /// <param name="message">Message to show to the user.</param>
    /// <param name="actionText">Label of the confirmation button.</param>
    /// <param name="danger">True to emphasize a destructive action.</param>
    /// <param name="onConfirm">Operation to run when the user confirms.</param>
    public void AskConfirm(string title, string message, string actionText, bool danger, Func<Task> onConfirm)
    {
        ConfirmTitle = title;
        ConfirmMessage = message;
        ConfirmActionText = actionText;
        ConfirmDanger = danger;
        _confirmAction = onConfirm;
        ConfirmOpen = true;
    }

    /// <returns>A task representing the confirmed operation.</returns>
    [RelayCommand]
    public async Task ConfirmAcceptAsync()
    {
        Func<Task>? action = _confirmAction;
        _confirmAction = null;
        ConfirmOpen = false;
        if (action is not null)
            await action();
    }

    [RelayCommand]
    public void ConfirmCancel()
    {
        _confirmAction = null;
        ConfirmOpen = false;
    }

    /// <summary>The server on this computer; null where there cannot be one.</summary>
    public ILocalServer? LocalServer => _platform.LocalServer;

    /// <summary>The keyboard shortcuts.</summary>
    public Shortcuts Shortcuts { get; }

    /// <summary>The hosts of the server's computers, for live desktops and taking control.</summary>
    public Desktops Desktops { get; }

    /// <summary>The platform's file picker, given by the view.</summary>
    public IFilePicker? Files { get; set; }

    /// <summary>
    /// Lets a person pick a built test suite (.zip), or a test project (.csproj) where the Studio builds them; null when
    /// they pick none or there is no picker.
    /// </summary>
    /// <returns>The selected project or bundle, or null if none was selected.</returns>
    public Task<PickedFile?> PickSuiteAsync() =>
        Files?.PickAsync(
            UiText.TestSuite,
            ProjectSuite is null ? UiText.TestSuiteZip : UiText.Spanish ? "Suite de pruebas o proyecto (.zip, .csproj)" : "Test suite or project (.zip, .csproj)",
            ProjectSuite is null ? ["*.zip"] : ["*.zip", "*.csproj"],
            ["application/zip"]
        ) ?? Task.FromResult<PickedFile?>(null);

    /// <summary>Adding a suite from a test project; null where the Studio cannot build.</summary>
    public ProjectSuiteViewModel? ProjectSuite { get; }

    /// <summary>What adding a suite takes here: a test project too where the Studio can build one.</summary>
    public string AddSuiteTip => ProjectSuite is null ? UiText.AddASuiteZip : UiText.AddASuiteATestProjectOr;

    /// <summary>Starts adding a suite from a test project picked; false when the file is not one, to be sent as it is.</summary>
    /// <param name="file">File selected in the project picker.</param>
    /// <returns>True when Studio accepted the file for a local project build.</returns>
    public bool AddProject(PickedFile file)
    {
        if (ProjectSuite is null || file.LocalPath is not { } path || !path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return false;
        _ = ProjectSuite.AddAsync(path);
        return true;
    }

    // ---- Areas ---------------------------------------------------------------------------------------------------

    /// <summary>The areas, in the order the navigation shows them.</summary>
    public IReadOnlyList<NavItem> Nav { get; }

    /// <summary>Servers and settings, as areas for a phone's More sheet.</summary>
    private readonly NavItem[] _pages;

    private IEnumerable<NavItem> AllItems => Nav.Concat(_pages);

    /// <summary>The areas always in a phone's bottom bar.</summary>
    public IEnumerable<NavItem> PrimaryNav => Nav.Where(item => item.Primary);

    /// <summary>The areas under More on a phone, those the person may see.</summary>
    public IReadOnlyList<NavItem> MoreNav => [.. AllItems.Where(item => !item.Primary && item.Shown)];

    private NavItem _slot;

    /// <summary>
    /// The area in a phone's bottom bar after the fixed ones: the one last opened from More, kept between starts;
    /// Computers until one is, or while the one kept is not shown to the person signed in.
    /// </summary>
    public NavItem PhoneSlot => _slot.Shown ? _slot : Nav.First(item => item.Id == "computers");

    /// <summary>Whether the area shown is under More and not in the bottom bar, so that More is marked.</summary>
    public bool MoreCurrent => MoreNav.Any(item => item.Current && item != PhoneSlot);

    /// <summary>Shows an area picked in the More sheet, which then takes the bottom bar's last place.</summary>
    /// <param name="item">Navigation entry chosen from the phone menu.</param>
    [RelayCommand]
    public void OpenFromMore(NavItem item)
    {
        if (item != _slot)
        {
            _slot = item;
            _platform.Settings.Set(SlotKey, item.Id);
            OnPropertyChanged(nameof(PhoneSlot));
        }
        Go(item.Id);
    }

    /// <summary>The area shown.</summary>
    [ObservableProperty]
    public partial PageViewModel? CurrentPage { get; private set; }

    /// <summary>The Home area.</summary>
    public HomeViewModel Home { get; }

    /// <summary>The Run area.</summary>
    public RunViewModel Run { get; }

    /// <summary>The Tests area: the server's test suites.</summary>
    public TestsViewModel Tests { get; }

    /// <summary>The Results area.</summary>
    public ResultsViewModel Results { get; }

    /// <summary>The Computers area.</summary>
    public ComputersViewModel Computers { get; }

    /// <summary>Apps of a computer: inspect, record, diagnose.</summary>
    public AppsViewModel Apps { get; }

    /// <summary>The server's own area, for its admins.</summary>
    public AdminViewModel Admin { get; }

    /// <summary>The Studio's settings.</summary>
    public SettingsViewModel Settings { get; }

    /// <summary>The servers the Studio knows, as a page.</summary>
    public ServersViewModel ServerList { get; }

    /// <summary>Shows an area by its key: an area of the navigation, settings or servers.</summary>
    /// <param name="id">Navigation identifier of the destination page.</param>
    public void Go(string id)
    {
        PageViewModel page = id switch
        {
            "settings" => Settings,
            "servers" => ServerList,
            _ => Nav.FirstOrDefault(item => item.Id == id && item.Shown)?.Page ?? Home,
        };
        foreach (NavItem item in AllItems)
            item.Current = item.Page == page;
        MoreOpen = false;
        OnPropertyChanged(nameof(MoreCurrent));
        if (CurrentPage == page)
            return;
        if (CurrentPage == Run)
            Run.LeaveMonitor();
        CurrentPage = page;
        OnPropertyChanged(nameof(OnSettings));
        OnPropertyChanged(nameof(OnServers));
        _ = RefreshAsync();
    }

    /// <summary>Shows an area: the command form of <see cref="Go"/>.</summary>
    /// <param name="id">Navigation identifier of the destination page.</param>
    [RelayCommand]
    public void Show(string id) => Go(id);

    /// <summary>Whether settings are shown, for the navigation.</summary>
    public bool OnSettings => CurrentPage == Settings;

    /// <summary>Whether the servers page is shown, for the navigation.</summary>
    public bool OnServers => CurrentPage == ServerList;

    // ---- Layout --------------------------------------------------------------------------------------------------

    /// <summary>Whether the Studio is in a window it draws the title bar of.</summary>
    [ObservableProperty]
    public partial bool OwnTitleBar { get; set; }

    /// <summary>Space for a list, a selection and its details side by side.</summary>
    [ObservableProperty]
    public partial bool ThreePanes { get; private set; }

    /// <summary>Wide: a full sidebar and panes side by side.</summary>
    [ObservableProperty]
    public partial bool IsWide { get; private set; } = true;

    /// <summary>Medium: an icon rail.</summary>
    [ObservableProperty]
    public partial bool IsMedium { get; private set; }

    /// <summary>Narrow, a phone: a bottom bar, one pane at a time.</summary>
    [ObservableProperty]
    public partial bool IsNarrow { get; private set; }

    /// <summary>Whether the person folded the sidebar into a rail.</summary>
    [ObservableProperty]
    public partial bool SidebarCollapsed { get; set; }

    /// <summary>Whether the side navigation shows labels.</summary>
    public bool SidebarLabels => IsWide && !SidebarCollapsed;

    /// <summary>Whether the areas' shortcut keys show: while the shortcuts' modifier is held, with the labels.</summary>
    public bool ShowKeys => ModifierHeld && SidebarLabels;

    /// <summary>Whether the shortcuts' modifier (Ctrl, or Cmd on macOS) is held, as the view says.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowKeys))]
    public partial bool ModifierHeld { get; set; }

    /// <summary>Whether there is side navigation at all.</summary>
    public bool ShowSide => !IsNarrow;

    /// <summary>
    /// The side navigation's width: open, as wide as its labels need; folded, its 20 px icons with the same 20 px inset on
    /// both sides, and its 1 px border.
    /// </summary>
    public double SideWidth => SidebarLabels ? double.NaN : 61;

    /// <summary>How many columns of cards fit.</summary>
    public int Columns =>
        IsNarrow ? 1
        : IsMedium ? 2
        : 3;

    /// <summary>Picks the layout for the width the Studio has.</summary>
    /// <param name="width">Available window width in device-independent units.</param>
    public void SetWidth(double width)
    {
        bool wasNarrow = IsNarrow;
        IsNarrow = width < 640;
        if (!wasNarrow && IsNarrow && !Run.MobileLive)
            Run.LeaveMonitor();
        IsMedium = !IsNarrow && width < 1024;
        IsWide = !IsNarrow && !IsMedium;
        ThreePanes = width >= 1200;
        // More is a phone's sheet; a wider window has the sidebar instead.
        if (!IsNarrow)
            MoreOpen = false;
        OnPropertyChanged(nameof(Columns));
        OnPropertyChanged(nameof(SidebarLabels));
        OnPropertyChanged(nameof(ShowSide));
        OnPropertyChanged(nameof(SideWidth));
    }

    partial void OnSidebarCollapsedChanged(bool value)
    {
        _platform.Settings.Set(SidebarKey, value ? "true" : "false");
        OnPropertyChanged(nameof(SidebarLabels));
        OnPropertyChanged(nameof(SideWidth));
    }

    /// <summary>
    /// Whether nobody sees the Studio: its window minimized. The area shown is not refreshed meanwhile, so the server is
    /// not asked for what nobody looks at, and is refreshed again at once when the window is back.
    /// </summary>
    public bool Hidden
    {
        get => _hidden;
        set
        {
            if (_hidden == value)
                return;
            _hidden = value;
            if (value)
                _refresh.Stop();
            else if (_started)
            {
                _refresh.Start();
                _ = RefreshAsync();
            }
        }
    }

    private bool _hidden;
    private bool _started;

    /// <summary>Folds or unfolds the sidebar.</summary>
    [RelayCommand]
    public void ToggleSidebar() => SidebarCollapsed = !SidebarCollapsed;

    /// <summary>Whether a phone's More sheet is open.</summary>
    [ObservableProperty]
    public partial bool MoreOpen { get; set; }

    /// <summary>Opens or closes the More sheet.</summary>
    [RelayCommand]
    public void ToggleMore() => MoreOpen = !MoreOpen;

    // ---- Theme ---------------------------------------------------------------------------------------------------

    private string _theme;

    /// <summary>The theme chosen: a palette's id, or system.</summary>
    public string Theme
    {
        get => _theme;
        set
        {
            if (!SetProperty(ref _theme, value))
                return;
            _platform.Settings.Set(ThemeKey, value);
            ApplyTheme();
        }
    }

    /// <summary>Makes the app look as the theme chosen says.</summary>
    public void ApplyTheme()
    {
        if (Application.Current is { } app)
            Themes.Apply(app, _theme);
    }

    // ---- Command palette and shortcuts --------------------------------------------------------------------------

    /// <summary>Whether the command palette is open.</summary>
    [ObservableProperty]
    public partial bool PaletteOpen { get; set; }

    /// <summary>What is typed in the palette.</summary>
    [ObservableProperty]
    public partial string PaletteQuery { get; set; } = "";

    /// <summary>The commands matching it.</summary>
    public ObservableCollection<AppCommand> PaletteItems { get; } = [];

    /// <summary>The command picked in the palette.</summary>
    [ObservableProperty]
    public partial AppCommand? PaletteSelected { get; set; }

    /// <summary>Every command, with its shortcut.</summary>
    /// <returns>Available commands with their current keyboard shortcuts.</returns>
    public IReadOnlyList<AppCommand> AllCommands()
    {
        List<AppCommand> commands =
        [
            .. Nav.Where(item => item.Shown)
                .Select(item => new AppCommand("go:" + item.Id, (UiText.Spanish ? $"Ir a {item.Label}" : $"Go to {item.Label}"), UiText.GoTo, item.Icon[5..], () => Go(item.Id))),
            new("go:settings", UiText.GoToSettings, UiText.GoTo, "Settings", () => Go("settings")),
            new("servers", UiText.ManageServers, UiText.Servers, "Server", () => Go("servers")),
            new("server:add", UiText.AddAServer, UiText.Servers, "Add", OpenAddServer),
            new("refresh", UiText.ConnectAgain, UiText.Servers, "Refresh", () => _ = ReconnectAsync()),
            new("sidebar", UiText.FoldOrUnfoldTheSidebar, UiText.View, "Sidebar", ToggleSidebar),
            new("help", UiText.Help, UiText.Help, "Help", () => HelpOpen = true),
            new("shortcuts", UiText.KeyboardShortcuts, UiText.Help, "Keyboard", () => OpenSettings("shortcuts")),
            .. Servers.Select(server => new AppCommand(
                $"server:{server.Name}",
                (UiText.Spanish ? $"Cambiar a {server.Name}" : $"Switch to {server.Name}"),
                UiText.Servers,
                "Server",
                () => Current = server
            )),
            .. Themes.All.Select(palette => new AppCommand(
                $"theme:{palette.Id}",
                (UiText.Spanish ? $"Tema: {palette.Name}" : $"Theme: {palette.Name}"),
                UiText.Theme,
                "Palette",
                () => Theme = palette.Id
            )),
            new("theme:system", UiText.ThemeMatchTheSystem, UiText.Theme, "Palette", () => Theme = Themes.System),
        ];
        return [.. commands.Select(command => command with { Gesture = Shortcuts.Show(Shortcuts.For(command.Id)) })];
    }

    /// <summary>Opens the palette, or closes it when open.</summary>
    [RelayCommand]
    public void TogglePalette()
    {
        PaletteOpen = !PaletteOpen;
        if (PaletteOpen)
        {
            PaletteQuery = "";
            FilterPalette();
        }
    }

    partial void OnPaletteQueryChanged(string value) => FilterPalette();

    private void FilterPalette()
    {
        string[] words = PaletteQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        PaletteItems.Set(
            AllCommands()
                .Where(command =>
                    words.All(word =>
                        command.Title.Contains(word, StringComparison.OrdinalIgnoreCase)
                        || command.Group.Contains(word, StringComparison.OrdinalIgnoreCase)
                    )
                )
        );
        PaletteSelected = PaletteItems.FirstOrDefault();
    }

    /// <summary>Moves the choice in the palette: "1" down, "-1" up.</summary>
    /// <param name="by">Direction in which to move the highlighted command.</param>
    [RelayCommand]
    public void MovePalette(string by)
    {
        if (PaletteItems.Count == 0)
            return;
        int at = PaletteSelected is null ? -1 : PaletteItems.IndexOf(PaletteSelected);
        PaletteSelected = PaletteItems[
            Math.Clamp(at + int.Parse(by, System.Globalization.CultureInfo.InvariantCulture), 0, PaletteItems.Count - 1)
        ];
    }

    /// <summary>Shows a part of the settings.</summary>
    /// <param name="section">Identifier of the section to display.</param>
    [RelayCommand]
    public void OpenSettings(string section)
    {
        Go("settings");
        Settings.Section = section;
    }

    /// <summary>Does the command picked in the palette.</summary>
    /// <param name="command">Command to run, or null for the highlighted command.</param>
    [RelayCommand]
    public void RunPalette(AppCommand? command = null)
    {
        command ??= PaletteSelected;
        PaletteOpen = false;
        command?.Run();
    }

    /// <summary>Does what a shortcut pressed belongs to; true when it belonged to something.</summary>
    /// <param name="gesture">Keyboard gesture in Studio shortcut notation.</param>
    /// <returns>True when the gesture matched an available command.</returns>
    public bool Press(string gesture)
    {
        if (Settings.Recording is not null)
            return Settings.Record(gesture);
        string? id = Shortcuts.Match(gesture, Shortcuts.Defaults.Keys);
        if (id is null)
            return false;
        switch (id)
        {
            case "palette":
                TogglePalette();
                break;
            case "sidebar":
                ToggleSidebar();
                break;
            case "help":
                HelpOpen = !HelpOpen;
                break;
            case "refresh":
                _ = ReconnectAsync();
                break;
            case "servers":
                Go("servers");
                break;
            default:
                Go(id["go:".Length..]);
                break;
        }
        return true;
    }

    // ---- Help ----------------------------------------------------------------------------------------------------

    /// <summary>Whether the help panel is open.</summary>
    [ObservableProperty]
    public partial bool HelpOpen { get; set; }

    /// <summary>Opens or closes help.</summary>
    [RelayCommand]
    public void ToggleHelp() => HelpOpen = !HelpOpen;

    // ---- Servers -------------------------------------------------------------------------------------------------

    /// <summary>The servers the Studio knows.</summary>
    public ObservableCollection<SavedServer> Servers { get; } = [];

    /// <summary>Whether there is more than one, to switch between.</summary>
    public bool HasOtherServers => Servers.Count > 1;

    /// <summary>The server shown.</summary>
    [ObservableProperty]
    public partial SavedServer? Current { get; set; }

    /// <summary>The connection to it, once made.</summary>
    public ServerClient? Client { get; private set; }

    /// <summary>What it is and who is signed in.</summary>
    [ObservableProperty]
    public partial ServerInfo? Info { get; private set; }

    /// <summary>Whether the Studio is connected to the server shown.</summary>
    public bool Connected => Info is not null;

    /// <summary>The connection's state in a few words.</summary>
    public string ConnectionText =>
        Connecting ? UiText.ConnectingPrompt
        : Connected ? UiText.Connected
        : UiText.NotConnected;

    /// <summary>The initial of the person signed in, for the account button.</summary>
    public string Initial => Info?.User is { Length: > 0 } user ? user[..1].ToUpperInvariant() : "?";

    /// <summary>The notifications shown at the top: the last message, and the runs started from the Studio.</summary>
    public ObservableCollection<Notice> Notices { get; } = [];

    /// <summary>Closes a notification.</summary>
    /// <param name="notice">Notification selected by the user.</param>
    [RelayCommand]
    public void Dismiss(Notice notice) => Notices.Remove(notice);

    /// <summary>Opens what a run's notification is about: the run live while it goes on, its result once it ended.</summary>
    /// <param name="notice">Notification selected by the user.</param>
    [RelayCommand]
    public void OpenNotice(Notice notice)
    {
        if (notice.Run is not { } run)
            return;
        if (run.Finished)
        {
            Notices.Remove(notice);
            Results.Show(run.Id);
        }
        else
            Run.Watch(run);
    }

    /// <summary>Shows a run started from the Studio as a notification that follows it until it ends.</summary>
    /// <param name="run">Run whose progress should be followed.</param>
    public void Follow(ServerRun run)
    {
        foreach (Notice message in Notices.Where(each => each.Run is null && each.Command is null).ToList())
            Notices.Remove(message);
        Notices.Insert(0, new Notice(run));
    }

    /// <summary>Takes how the runs followed by notifications go now.</summary>
    private async Task RefreshNoticesAsync(ServerClient client)
    {
        List<Notice> going = [.. Notices.Where(each => each.Run is { Finished: false })];
        if (going.Count == 0)
            return;
        IReadOnlyList<ServerRun> runs = await client.Server.RunsAsync();
        foreach (Notice notice in going)
        {
            if (runs.FirstOrDefault(each => each.Id == notice.Run!.Id) is not { } run)
                continue;
            notice.Update(run, await client.Server.RunTestsAsync(run.Id));
        }
    }

    /// <summary>Plain messages that are not failures go after a while.</summary>
    private async Task FadeAsync(Notice notice)
    {
        await Task.Delay(TimeSpan.FromSeconds(8));
        if (notice.Kind != NoticeKind.Failure)
            Notices.Remove(notice);
    }

    /// <summary>Whether a connection is being made.</summary>
    [ObservableProperty]
    public partial bool Connecting { get; private set; }

    partial void OnConnectingChanged(bool value) => OnPropertyChanged(nameof(ConnectionText));

    /// <summary>Whether the signed-in person may change the server.</summary>
    public bool IsAdmin => Info?.Admin == true;

    // ---- Adding a server and signing in -------------------------------------------------------------------------

    /// <summary>Whether the dialog to add a server or sign in is shown.</summary>
    [ObservableProperty]
    public partial bool AskingSignIn { get; set; }

    /// <summary>Whether the dialog is for a server the Studio does not know yet.</summary>
    [ObservableProperty]
    public partial bool AddingServer { get; set; }

    /// <summary>The name to give a server being added.</summary>
    [ObservableProperty]
    public partial string FormName { get; set; } = "";

    /// <summary>The address of a server being added.</summary>
    [ObservableProperty]
    public partial string FormAddress { get; set; } = "";

    /// <summary>Who signs in.</summary>
    [ObservableProperty]
    public partial string FormUser { get; set; } = "";

    /// <summary>Their password; never kept.</summary>
    [ObservableProperty]
    public partial string FormPassword { get; set; } = "";

    /// <summary>The fingerprint a server never seen showed, to be checked with whoever runs it.</summary>
    [ObservableProperty]
    public partial string? UnknownFingerprint { get; set; }

    /// <summary>What went wrong in the dialog.</summary>
    [ObservableProperty]
    public partial string FormError { get; set; } = "";

    /// <summary>Loads the theme and the servers known, and connects to the last one shown.</summary>
    /// <returns>A task that completes after initializing Studio and attempting the initial connection.</returns>
    public async Task StartAsync()
    {
        ApplyTheme();
        Go("home");
        Updates.CheckInBackground();
        try
        {
            await LoadAsync();
        }
#pragma warning disable CA1031 // Shown to the person; the Studio goes on.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Say((UiText.Spanish ? $"No se pudo iniciar Studio: {exception.Message}" : $"The Studio could not start: {exception.Message}"), error: true);
        }
    }

    private async Task LoadAsync()
    {
        await Task.Yield();
        try
        {
            foreach (
                SavedServer server in JsonSerializer.Deserialize(
                    _platform.Settings.Get(ServersKey) ?? "[]",
                    SettingsJson.Default.SavedServerArray
                ) ?? []
            )
                Servers.Add(server);
        }
        catch (JsonException)
        {
            // Settings from an older Studio: start again.
        }
        if (_platform.LocalServer is not null && Servers.All(server => !server.IsLocal))
            Servers.Insert(0, new SavedServer("This computer", ""));
        string? last = _platform.Settings.Get(LastKey);
        if (_platform.OpenedWith is { Length: > 0 } opened)
        {
            SavedServer linked = Servers.FirstOrDefault(server => server.Address == opened) ?? new SavedServer(opened, opened);
            if (!Servers.Contains(linked))
                Servers.Add(linked);
            last = linked.Name;
        }
        SavedServer? first = Servers.FirstOrDefault(server => server.Name == last) ?? Servers.FirstOrDefault();
        _started = true;
        if (!Hidden)
            _refresh.Start();
        if (first is null)
            OpenAddServer();
        else
            Current = first;
    }

    /// <summary>Shows a message: what is going on, or what went wrong.</summary>
    /// <param name="message">Message to show to the user.</param>
    /// <param name="error">True to display the message as an error.</param>
    public void Say(string message, bool error = false) => Say(message, error ? NoticeKind.Failure : NoticeKind.Info);

    /// <summary>Shows a message of a kind, in place of the last one.</summary>
    /// <param name="message">Message to show to the user.</param>
    /// <param name="kind">Severity of the notification.</param>
    public void Say(string message, NoticeKind kind)
    {
        foreach (Notice before in Notices.Where(each => each.Run is null && each.Command is null).ToList())
            Notices.Remove(before);
        Notice notice = new(message, kind);
        Notices.Insert(0, notice);
        if (kind != NoticeKind.Failure)
            _ = FadeAsync(notice);
    }

    partial void OnCurrentChanged(SavedServer? value)
    {
        if (value is not null)
            _ = ConnectAsync(value, null);
    }

    partial void OnInfoChanged(ServerInfo? value)
    {
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(Connected));
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(Initial));
        foreach (NavItem item in Nav)
            item.Shown = !item.AdminOnly || IsAdmin;
        OnPropertyChanged(nameof(MoreNav));
        OnPropertyChanged(nameof(PhoneSlot));
        OnPropertyChanged(nameof(MoreCurrent));
        if (CurrentPage is not null && Nav.FirstOrDefault(item => item.Page == CurrentPage) is { Shown: false })
            Go("home");
    }

    /// <summary>Remembers the servers known.</summary>
    public void SaveServers() =>
        _platform.Settings.Set(ServersKey, JsonSerializer.Serialize(Servers.ToArray(), SettingsJson.Default.SavedServerArray));

    /// <summary>Opens the dialog to add a server.</summary>
    [RelayCommand]
    public void OpenAddServer()
    {
        FormName = "";
        FormAddress = "";
        FormUser = "";
        FormPassword = "";
        FormError = "";
        UnknownFingerprint = null;
        AddingServer = true;
        AskingSignIn = true;
    }

    /// <summary>
    /// Opens the dialog to add a server heard on the network, its name and address filled in. Its certificate is still
    /// trusted only once the person has compared its fingerprint, which it announced, with what its admins say.
    /// </summary>
    /// <param name="found">Server advertised on the local network.</param>
    public void OpenAddFound(FoundServer found)
    {
        OpenAddServer();
        FormName = found.Announcement.Name;
        FormAddress = found.Address;
        Announced = found.Announcement.Fingerprint;
    }

    /// <summary>The fingerprint the server being added announced on the network, to compare with the one it shows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AnnouncedNote))]
    public partial string? Announced { get; private set; }

    /// <summary>How the fingerprint the server shows compares with the one it announced; empty when there is none.</summary>
    public string AnnouncedNote =>
        Announced is null || UnknownFingerprint is null ? ""
        : string.Equals(Announced, UnknownFingerprint, StringComparison.OrdinalIgnoreCase)
            ? UiText.TheSameAsItAnnouncedOnThe
        : UiText.Spanish ? "La huella del certificado no coincide con la anunciada en la red. Alguien podría estar interceptando la conexión. No te conectes."
        : "It differs from the one announced on the network: something is in between. Do not connect.";

    partial void OnUnknownFingerprintChanged(string? value) => OnPropertyChanged(nameof(AnnouncedNote));

    /// <summary>Opens the dialog to change a server known: its name, address or who signs in.</summary>
    /// <param name="server">Saved server entry.</param>
    public void OpenEditServer(SavedServer server)
    {
        FormName = server.Name;
        FormAddress = server.Address;
        FormUser = server.User ?? "";
        FormPassword = "";
        FormError = "";
        UnknownFingerprint = null;
        AddingServer = false;
        AskingSignIn = true;
    }

    /// <summary>Closes the dialog.</summary>
    [RelayCommand]
    public void CloseForm()
    {
        AskingSignIn = false;
        FormPassword = "";
    }

    /// <summary>Connects with what the dialog says: a new server, or a password for one known.</summary>
    /// <returns>A task representing the sign-in or connection attempt.</returns>
    [RelayCommand]
    public async Task SubmitFormAsync()
    {
        string address = FormAddress.Trim();
        SavedServer server = new(
            FormName.Trim().Length > 0 ? FormName.Trim() : address,
            address,
            FormUser.Trim().Length > 0 ? FormUser.Trim() : null,
            UnknownFingerprint ?? Servers.FirstOrDefault(each => each.Address == address)?.Fingerprint
        );
        if (server.Address.Length == 0)
        {
            FormError = UiText.AnAddressIsNeededANameOr;
            return;
        }
        if (await ConnectAsync(server, FormPassword))
        {
            int existing = Servers.ToList().FindIndex(each => each.Address == server.Address);
            if (existing >= 0)
                Servers[existing] = server;
            else
                Servers.Add(server);
            SaveServers();
            AskingSignIn = false;
            UnknownFingerprint = null;
            FormPassword = "";
            if (Current != server)
            {
                _connectingTo = server;
                Current = server;
            }
        }
    }

    private SavedServer? _connectingTo;

    /// <summary>Forgets a server; the one shown when none is given.</summary>
    /// <param name="server">Server to forget, or null for the current server.</param>
    [RelayCommand]
    public void ForgetServer(SavedServer? server = null)
    {
        server ??= Current;
        if (server is not { IsLocal: false })
            return;
        try
        {
            Apps.RemoveSavedDrafts(server);
        }
        catch (Exception error)
        {
            Say(error.Message, error: true);
            return;
        }
        if (Current == server)
            Apps.ClearSession();
        Servers.Remove(server);
        SaveServers();
        if (Current == server)
            Current = Servers.FirstOrDefault();
        AskingSignIn = false;
    }

    /// <summary>Signs out of the server shown: the connection closes, and the next one asks for the password.</summary>
    [RelayCommand]
    public void SignOut()
    {
        Client?.Dispose();
        Client = null;
        Apps.ClearSession();
        Info = null;
        if (Current is { IsLocal: false } server)
            OpenEditServer(server);
    }

    /// <summary>Connects to a server; with no password for a shared server, asks for one.</summary>
    private async Task<bool> ConnectAsync(SavedServer server, string? password)
    {
        if (_connectingTo == server && Client is not null && Info is not null)
        {
            _connectingTo = null;
            return true;
        }
        _certificateMismatch = null;
        Connecting = true;
        FormError = "";
        Client?.Dispose();
        Client = null;
        Apps.ClearSession(server);
        Info = null;
        try
        {
            ServerClient client;
            if (server.IsLocal)
            {
                (string address, string fingerprint) = await _platform.LocalServer!.StartAsync();
                client = await ServerClient.ConnectAsync(address, null, null, fingerprint);
            }
            else if (password is null && server.User is not null)
            {
                OpenEditServer(server);
                return false;
            }
            else
                client = await ServerClient.ConnectAsync(server.Address, server.User, password, server.Fingerprint);
            Client = client;
            Info = await client.Server.InfoAsync();
            if (!Info.Tester)
                Apps.ForgetDrafts();
            Listen(client);
            _platform.Settings.Set(LastKey, server.Name);
            // A message that the server could not be reached no longer holds once it is.
            foreach (
                Notice stale in Notices
                    .Where(each =>
                        each.Run is null
                        && (
                            each.Kind != NoticeKind.Failure
                            || each.Text.StartsWith($"{server.Name}", StringComparison.Ordinal)
                            || each.Text.StartsWith(UiText.LostConnectionPrefix, StringComparison.Ordinal)
                            || each.Text.StartsWith(UiText.ReconnectingPrefix, StringComparison.Ordinal)
                            || each.Text.Contains("JSON-RPC connection", StringComparison.Ordinal)
                        )
                    )
                    .ToList()
            )
                Notices.Remove(stale);
            await RefreshAsync();
            return true;
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("is not known", StringComparison.Ordinal))
        {
            UnknownFingerprint = exception.Message[(exception.Message.LastIndexOf(' ') + 1)..];
            if (!AskingSignIn)
                OpenEditServer(server);
            UnknownFingerprint = exception.Message[(exception.Message.LastIndexOf(' ') + 1)..];
            return false;
        }
#pragma warning disable CA1031 // Whatever stopped the connection is shown; the Studio goes on.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // A changed identity needs review. Repeated background attempts obscure the warning.
            if (exception is InvalidOperationException && exception.Message.Contains("does not have the certificate expected", StringComparison.Ordinal))
                _certificateMismatch = server;
            if (AskingSignIn)
                FormError = Unreached(exception) ? UiText.NotReachedCheckTheAddressAndThat : exception.Message;
            else
                Say(Unreached(exception) ? UiText.Spanish ? $"No se ha podido conectar con {server.Name}." : $"{server.Name} is not reached." : $"{server.Name}: {exception.Message}", error: true);
            return false;
        }
        finally
        {
            Connecting = false;
        }
    }

    /// <summary>
    /// Whether a connection failed because nothing answered at the address. Its own message is not shown: a trimmed app
    /// (Android) has only the resource key, such as net_webstatus_ConnectFailure.
    /// </summary>
    private static bool Unreached(Exception exception) =>
        exception
            is System.Net.WebSockets.WebSocketException
                or System.Net.Http.HttpRequestException
                or System.Net.Sockets.SocketException
                or TimeoutException;

    /// <summary>Connects again to the server shown.</summary>
    /// <returns>A task representing the reconnection attempt.</returns>
    [RelayCommand]
    public async Task ReconnectAsync()
    {
        if (Current is { } server)
            await ConnectAsync(server, null);
    }

    private SavedServer? _certificateMismatch;
    private DateTime _lastTry = DateTime.UtcNow;

    /// <summary>Refreshes the area shown.</summary>
    /// <returns>A task that completes after refreshing the active page.</returns>
    public async Task RefreshAsync()
    {
        if (_refreshing || AskingSignIn || CurrentPage is null)
            return;
        if (Client is null || Info is null)
        {
            if (CurrentPage.WorksOffline)
                await CurrentPage.RefreshOfflineAsync();
            // A server that needs no password is tried again now and then, so that it is back once it is up.
            if (
                Current is { } server
                && (server.IsLocal || server.User is null)
                && server != _certificateMismatch
                && !Connecting
                && DateTime.UtcNow - _lastTry > TimeSpan.FromSeconds(4)
            )
            {
                _lastTry = DateTime.UtcNow;
                await ConnectAsync(server, null);
            }
            return;
        }
        _refreshing = true;
        ServerClient active = Client;
        try
        {
            await CurrentPage.RefreshAsync(active);
            await RefreshNoticesAsync(active);
            TimeSpan desired = Run.Watched is { Run.Finished: false } ? TimeSpan.FromMilliseconds(750) : TimeSpan.FromSeconds(3);
            if (_refresh.Interval != desired)
                _refresh.Interval = desired;
        }
        catch (Exception exception)
            when (exception is StreamJsonRpc.RemoteInvocationException or StreamJsonRpc.ConnectionLostException or ObjectDisposedException)
        {
            if (exception is StreamJsonRpc.RemoteInvocationException)
                Say(exception.Message, error: true);
            else
                HandleConnectionLost(active);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void HandleConnectionLost(ServerClient? failedClient)
    {
        if (failedClient is not null && failedClient != Client)
            return;
        Client?.Dispose();
        Client = null;
        Apps.ClearSession(Current);
        Info = null;
        if (Current is { } server && (server.IsLocal || server.User is null))
        {
            Say($"{UiText.ReconnectingPrefix}{server.Name}…");
            if (!Connecting && DateTime.UtcNow - _lastTry > TimeSpan.FromSeconds(2))
            {
                _lastTry = DateTime.UtcNow;
                _ = ConnectAsync(server, null);
            }
        }
        else
            Say($"{UiText.LostConnectionPrefix}{Current?.Name}. " +
                (UiText.Spanish ? "Vuelve a conectarte para continuar." : "Connect again to go on."), error: true);
    }

    /// <summary>Runs a server call, showing what went wrong instead of failing.</summary>
    /// <param name="call">Operation to invoke on the current authenticated connection.</param>
    /// <returns>True when the call completed successfully.</returns>
    public async Task<bool> TryAsync(Func<ServerClient, Task> call)
    {
        if (Client is not { } client)
        {
            Say(UiText.NotConnectedLabel, error: true);
            return false;
        }
        try
        {
            await call(client);
            return true;
        }
        catch (Exception exception) when (exception is StreamJsonRpc.ConnectionLostException or ObjectDisposedException)
        {
            HandleConnectionLost(client);
            return false;
        }
#pragma warning disable CA1031 // Shown to the person; the Studio goes on.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Say(exception.Message, error: true);
            return false;
        }
    }
}

/// <summary>An area of the Studio, refreshed from the server while shown.</summary>
public abstract class PageViewModel(MainViewModel main) : ObservableObject
{
    /// <summary>The Studio.</summary>
    public MainViewModel Main { get; } = main;

    /// <summary>Whether it shows something without a server.</summary>
    public virtual bool WorksOffline => false;

    /// <summary>Reads what the area shows.</summary>
    public abstract Task RefreshAsync(ServerClient client);

    /// <summary>Refreshes it without a server.</summary>
    public virtual Task RefreshOfflineAsync() => Task.CompletedTask;
}
