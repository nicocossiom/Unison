using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Unison.Host;

/// <summary>Which colours the tray's flyout and menu take.</summary>
internal enum TrayMode
{
    /// <summary>Windows 10 and 11 with a light taskbar.</summary>
    Light,

    /// <summary>Windows 10 and 11 with a dark taskbar.</summary>
    Dark,

    /// <summary>The system's colours: Windows without a taskbar mode (Windows 7, older Windows 10) and high contrast.</summary>
    System,
}

/// <summary>The colours of the flyout for one mode. Colours with alpha are drawn over the window's background.</summary>
internal sealed record TrayPalette(
    TrayMode Mode,
    Color Back,
    Color Footer,
    Color Text,
    Color Secondary,
    Color Disabled,
    Color Divider,
    Color Fill,
    Color FillHover,
    Color FillPressed,
    Color SubtleHover,
    Color SubtlePressed,
    Color Stroke,
    Color Accent,
    Color AccentHover,
    Color AccentPressed,
    Color AccentText,
    Color SwitchOff,
    Color Focus
)
{
    private static readonly Color Red = Color.FromArgb(0xDF, 0x00, 0x24);
    private static readonly Color Garnet = Color.FromArgb(0x86, 0x00, 0x15);

    public static readonly TrayPalette Light = new(
        TrayMode.Light,
        Back: Color.FromArgb(0xF9, 0xF9, 0xF9),
        Footer: Color.FromArgb(0x0A, 0x00, 0x00, 0x00),
        Text: Color.FromArgb(0xE4, 0x00, 0x00, 0x00),
        Secondary: Color.FromArgb(0x9E, 0x00, 0x00, 0x00),
        Disabled: Color.FromArgb(0x5C, 0x00, 0x00, 0x00),
        Divider: Color.FromArgb(0x14, 0x00, 0x00, 0x00),
        Fill: Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF),
        FillHover: Color.FromArgb(0x80, 0xF9, 0xF9, 0xF9),
        FillPressed: Color.FromArgb(0x4D, 0xF9, 0xF9, 0xF9),
        SubtleHover: Color.FromArgb(0x09, 0x00, 0x00, 0x00),
        SubtlePressed: Color.FromArgb(0x06, 0x00, 0x00, 0x00),
        Stroke: Color.FromArgb(0x1A, 0x00, 0x00, 0x00),
        Accent: Red,
        AccentHover: Color.FromArgb(0xE6, Red),
        AccentPressed: Garnet,
        AccentText: Color.White,
        SwitchOff: Color.FromArgb(0x8A, 0x00, 0x00, 0x00),
        Focus: Color.FromArgb(0xE4, 0x00, 0x00, 0x00)
    );

    public static readonly TrayPalette Dark = new(
        TrayMode.Dark,
        Back: Color.FromArgb(0x2C, 0x2C, 0x2C),
        Footer: Color.FromArgb(0x30, 0x00, 0x00, 0x00),
        Text: Color.White,
        Secondary: Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF),
        Disabled: Color.FromArgb(0x5D, 0xFF, 0xFF, 0xFF),
        Divider: Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF),
        Fill: Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF),
        FillHover: Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF),
        FillPressed: Color.FromArgb(0x08, 0xFF, 0xFF, 0xFF),
        SubtleHover: Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF),
        SubtlePressed: Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF),
        Stroke: Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF),
        Accent: Red,
        AccentHover: Color.FromArgb(0xE6, Red),
        AccentPressed: Garnet,
        AccentText: Color.White,
        SwitchOff: Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF),
        Focus: Color.White
    );

    /// <summary>The system's colours, read when asked so that a change of theme shows the next time.</summary>
    public static TrayPalette System() =>
        new(
            TrayMode.System,
            Back: SystemColors.Window,
            Footer: SystemColors.Control,
            Text: SystemColors.WindowText,
            Secondary: SystemColors.WindowText,
            Disabled: SystemColors.GrayText,
            Divider: SystemColors.ControlDark,
            Fill: SystemColors.Control,
            FillHover: SystemColors.ControlLight,
            FillPressed: SystemColors.ControlDark,
            SubtleHover: SystemColors.Control,
            SubtlePressed: SystemColors.ControlDark,
            Stroke: SystemColors.ControlDarkDark,
            Accent: SystemColors.Highlight,
            AccentHover: SystemColors.Highlight,
            AccentPressed: SystemColors.Highlight,
            AccentText: SystemColors.HighlightText,
            SwitchOff: SystemColors.WindowText,
            Focus: SystemColors.WindowText
        );

    /// <summary>The palette for a mode.</summary>
    public static TrayPalette For(TrayMode mode) =>
        mode switch
        {
            TrayMode.Light => Light,
            TrayMode.Dark => Dark,
            _ => System(),
        };
}

/// <summary>
/// What Windows offers the tray's flyout and menu, checked by build: the taskbar's light or dark mode (Windows 10 1903
/// and later), rounded corners (Windows 11), the transient-window backdrop (Windows 11 22H2), dark native menus
/// (Windows 10 1903 and later). Every call into the window manager or the theme library is guarded, so on older
/// Windows it does nothing.
/// </summary>
internal static class TrayTheme
{
    private const int Windows10Version1903 = 18362;
    private const int Windows11 = 22000;

    /// <summary>A mode to use instead of the taskbar's, for rendering the flyout in each.</summary>
    public static TrayMode? Forced { get; set; }

    private static readonly int Build = ReadBuild();

    /// <summary>Whether DWM rounds and borders the flyout itself, as on Windows 11.</summary>
    public static bool RoundedByWindows => Build >= Windows11 && !SystemInformation.HighContrast;

    /// <summary>The taskbar's mode where Windows has one, the system's colours where it has none and in high contrast.</summary>
    public static TrayMode Mode()
    {
        if (Forced is { } forced)
            return forced;
        if (SystemInformation.HighContrast || Build < Windows10Version1903)
            return TrayMode.System;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") switch
            {
                int light when light != 0 => TrayMode.Light,
                int => TrayMode.Dark,
                _ => TrayMode.System,
            };
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return TrayMode.System;
        }
    }

    /// <summary>The family for text, with the weight given: Segoe UI Variable where Windows has it, Segoe UI where not.</summary>
    public static FontFamily Family(bool semibold)
    {
        string[] names = semibold
            ? ["Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI"]
            : ["Segoe UI Variable Text", "Segoe UI"];
        foreach (string name in names)
        {
            try
            {
                return new FontFamily(name);
            }
            catch (ArgumentException)
            {
                // Not installed: the next one.
            }
        }
        return SystemFonts.MessageBoxFont.FontFamily;
    }

    /// <summary>
    /// Gives a top-level window Windows 11's look: rounded corners and a dark or light frame. Its background stays
    /// solid, which text drawn with ClearType needs.
    /// </summary>
    public static void Dress(IntPtr window, TrayMode mode)
    {
        if (Build < Windows11)
            return;
        try
        {
            int dark = mode == TrayMode.Dark ? 1 : 0;
            DwmSetWindowAttribute(window, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
            int round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(window, DwmWindowCornerPreference, ref round, sizeof(int));
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // No desktop window manager: Windows' default frame.
        }
    }

    /// <summary>
    /// Has Windows draw this program's native menus dark or light as the taskbar is, from Windows 10 1903 on; does
    /// nothing on older Windows. Called before each menu, so a change of mode shows the next time.
    /// </summary>
    public static void PrepareMenus(IntPtr owner)
    {
        if (Build < Windows10Version1903)
            return;
        try
        {
            IntPtr uxtheme = LoadLibrary("uxtheme.dll");
            if (uxtheme == IntPtr.Zero)
                return;
            IntPtr setMode = GetProcAddress(uxtheme, new IntPtr(135));
            IntPtr flush = GetProcAddress(uxtheme, new IntPtr(136));
            IntPtr allowWindow = GetProcAddress(uxtheme, new IntPtr(133));
            if (setMode == IntPtr.Zero || flush == IntPtr.Zero)
                return;
            TrayMode mode = Mode();
            // 0 default, 2 force dark, 3 force light.
            int preferred = mode switch
            {
                TrayMode.Dark => 2,
                TrayMode.Light => 3,
                _ => 0,
            };
            Marshal.GetDelegateForFunctionPointer<SetPreferredAppMode>(setMode)(preferred);
            if (allowWindow != IntPtr.Zero)
                Marshal.GetDelegateForFunctionPointer<AllowDarkModeForWindow>(allowWindow)(owner, mode == TrayMode.Dark);
            Marshal.GetDelegateForFunctionPointer<FlushMenuThemes>(flush)();
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            // Menus keep Windows' default colours.
        }
    }

    /// <summary>The scale of the monitor that has the point, 96 being 100 %.</summary>
    public static int DpiAt(Point point)
    {
        try
        {
            IntPtr monitor = MonitorFromPoint(
                point,
                2 /* MONITOR_DEFAULTTONEAREST */
            );
            if (
                GetDpiForMonitor(
                    monitor,
                    0 /* MDT_EFFECTIVE_DPI */
                    ,
                    out uint dpiX,
                    out _
                ) == 0
                && dpiX > 0
            )
                return (int)dpiX;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // Windows 7 and 8: one scale for every monitor.
        }
        using Graphics screen = Graphics.FromHwnd(IntPtr.Zero);
        return (int)Math.Round(screen.DpiX);
    }

    /// <summary>Whether Windows animates what opens and closes (Performance options: "Animate controls and elements").</summary>
    public static bool Animates()
    {
        bool animate = true;
        return !SystemParametersInfo(
                0x1042 /* SPI_GETCLIENTAREAANIMATION */
                ,
                0,
                ref animate,
                0
            ) || animate;
    }

    private static int ReadBuild()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key?.GetValue("CurrentBuildNumber") is string text && int.TryParse(text, out int build))
                return build;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException)
        {
            // Read from the version below.
        }
        return Environment.OSVersion.Version.Build;
    }

    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmWindowCornerPreference = 33;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int SetPreferredAppMode(int mode);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void FlushMenuThemes();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool AllowDarkModeForWindow(IntPtr window, [MarshalAs(UnmanagedType.U1)] bool allow);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string name);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, int flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(int action, int param, ref bool value, int winIni);
}
