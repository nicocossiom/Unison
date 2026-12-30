using Unison.Driver;
using Unison.Driver.Controls;
using Unison.Protocol;

namespace Unison.Studio.UiTests;

/// <summary>The Studio's own settings, kept in its data folder, and finding a page from the command palette.</summary>
[Actor("tester", Apps = ["studio"])]
public static class SettingsTests
{
    private static StudioHome _home = null!;
    private static AutomatedApp _studio = null!;

    [UnisonBeforeAll]
    public static async Task StartAsync(UnisonTestContext test)
    {
        _home = StudioHome.Create("settings");
        _studio = await _home.LaunchStudioAsync(await test.ComputerAsync("tester"));
        await _studio.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(60));
    }

    [UnisonTest(
        "S06.01 Folds the sidebar",
        Description = "Folding the sidebar keeps it beside the page, never over it, and the Studio remembers it.",
        Scenario = "Settings"
    )]
    public static async Task FoldsTheSidebarAsync(UnisonTestContext test)
    {
        await test.StepAsync("Open the appearance settings");
        await _studio.Ui.ClickAsync("@Settings");
        await _studio.Ui.ClickAsync("SettingsAppearance");
        await _studio.Ui.Expect<CheckBox>("FoldSidebar").ToBeUncheckedAsync();
        await _studio.Ui.Expect("Side").ToNotOverlapAsync("PageHost");

        await test.StepAsync("Fold the sidebar");
        await _studio.Ui.CheckAsync("FoldSidebar");
        await _studio.Ui.Expect<CheckBox>("FoldSidebar").ToBeCheckedAsync();
        await _studio.Ui.Expect("Side").ToNotOverlapAsync("PageHost");
        await test.WaitUntilAsync(() => Task.FromResult(_home.Setting("sidebar-collapsed") == "true"), "the folded sidebar to be kept");

        await test.StepAsync("Unfold it");
        await _studio.Ui.UncheckAsync("FoldSidebar");
        await test.WaitUntilAsync(() => Task.FromResult(_home.Setting("sidebar-collapsed") == "false"), "the unfolded sidebar to be kept");
    }

    [UnisonTest(
        "S06.02 Changes the theme",
        Description = "A theme chosen is applied at once and kept for the next start.",
        Scenario = "Settings"
    )]
    public static async Task ChangesTheThemeAsync(UnisonTestContext test)
    {
        await _studio.Ui.ClickAsync("@Settings");
        await _studio.Ui.ClickAsync("SettingsAppearance");
        string before = _home.Setting("theme") ?? "";

        await test.StepAsync("Choose another theme");
        string? other = null;
        foreach (ItemInfo theme in await _studio.Ui.ItemsAsync("ThemeChoices"))
        {
            if (await _studio.Ui.GetAsync($"ThemeChoices/@{theme.Text}", "IsChecked") == "False")
            {
                other = theme.Text;
                break;
            }
        }
        await _studio.Ui.ClickAsync($"ThemeChoices/@{Check.NotNull(other)}");
        await _studio.Ui.Expect<CheckBox>($"ThemeChoices/@{other}").ToBeCheckedAsync();

        await test.StepAsync("See it kept");
        string kept = await test.WaitForAsync(
            () => Task.FromResult(_home.Setting("theme") ?? ""),
            theme => theme != before,
            "the theme to be kept"
        );
        Check.NotEqual(before, kept);
    }

    [UnisonTest(
        "S06.03 Says its version and role",
        Description = "About says the Studio's version; Account says the tester is the admin of their own server.",
        Scenario = "Settings"
    )]
    public static async Task SaysItsVersionAsync(UnisonTestContext test)
    {
        await _studio.Ui.ClickAsync("@Settings");
        await test.StepAsync("Read About");
        await _studio.Ui.ClickAsync("SettingsAbout");
        await _studio.Ui.Expect("StudioVersion").ToShowAsync("Version ");

        await test.StepAsync("Read Account");
        await _studio.Ui.ClickAsync("SettingsAccount");
        await _studio.Ui.Expect("AccountRole").ToShowAsync("Admin");
        await _studio.Ui.Expect("SignOutButton").ToStayGoneAsync(TimeSpan.Zero);
    }

    [UnisonTest(
        "S06.04 Goes to a page from the command palette",
        Description = "The palette takes the focus as it opens and goes to the page typed.",
        Scenario = "Settings"
    )]
    public static async Task GoesToAPageAsync(UnisonTestContext test)
    {
        await test.StepAsync("Open the palette");
        await _studio.Ui.ClickAsync("TitleSearch");
        await _studio.Ui.ExpectFocusOnAsync("PaletteBox");

        await test.StepAsync("Go to the computers");
        await _studio.Ui.TypeAsync("PaletteBox", "Computers");
        await _studio.Ui.KeysAsync("PaletteBox", "Enter");
        await _studio.Ui.Expect("ComputersSummary").ToBeVisibleAsync();
        await _studio.Ui.Expect("PaletteBox").ToBeGoneAsync();
    }

    [UnisonTest(
        "S06.05 Switches to Spanish on restart",
        Description = "A stored language choice affects labels without changing automation identifiers.",
        Scenario = "Settings"
    )]
    public static async Task SwitchesToSpanishAsync(UnisonTestContext test)
    {
        await _studio.Ui.ClickAsync("@Settings");
        await _studio.Ui.ClickAsync("SettingsAppearance");
        await _studio.Ui.SelectAsync("StudioLanguage", "Español");
        await test.WaitUntilAsync(() => Task.FromResult(_home.Setting("language") == "es"), "the Spanish preference to be saved");

        var reopened = StudioHome.Create("spanish");
        File.Copy(Path.Combine(_home.Folder, "studio.json"), Path.Combine(reopened.Folder, "studio.json"));
        var fresh = await reopened.LaunchStudioAsync(await test.ComputerAsync("tester"));
        await fresh.Ui.Expect("ConnectionState").ToSayAsync("Conectado", within: TimeSpan.FromSeconds(60));
        await fresh.Ui.Expect("ServerName").ToSayAsync("Este equipo");
        await fresh.Ui.ClickAsync("@Configuración");
        await fresh.Ui.ClickAsync("SettingsAccount");
        await fresh.Ui.Expect("AccountRole").ToShowAsync("Administrador");
    }

    [UnisonAfterAll]
    public static void CleanUp() => StudioHome.CleanUp();
}
