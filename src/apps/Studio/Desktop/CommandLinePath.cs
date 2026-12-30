using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Unison.Studio.Desktop;

/// <summary>
/// The installed Studio's folder on the user's PATH, so that <c>unison</c> beside it runs from any terminal and
/// coding assistants start its MCP server by name. Added when the Studio is installed, removed when it is uninstalled;
/// the folder (the installation's <c>current</c>) stays the same across updates.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class CommandLinePath
{
    private static string Folder => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

    public static void Add() => Change(folders => folders.Any(Same) ? folders : [.. folders, Folder]);

    public static void Remove() => Change(folders => [.. folders.Where(folder => !Same(folder))]);

    private static bool Same(string folder) =>
        string.Equals(folder.TrimEnd(Path.DirectorySeparatorChar), Folder, StringComparison.OrdinalIgnoreCase);

    private static void Change(Func<string[], string[]> change)
    {
        using RegistryKey environment = Registry.CurrentUser.CreateSubKey("Environment");
        // Read as written, so that %USERPROFILE% and the like stay as they are.
        string current = environment.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        string[] folders = [.. current.Split(';', StringSplitOptions.RemoveEmptyEntries)];
        string[] changed = change(folders);
        if (changed.SequenceEqual(folders))
            return;
        environment.SetValue("Path", string.Join(';', changed), RegistryValueKind.ExpandString);
        // Terminals opened from now on see it.
        _ = SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "Environment", 0x0002, 5000, out _);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr window,
        uint message,
        IntPtr wParam,
        string lParam,
        uint flags,
        uint timeout,
        out IntPtr result
    );
}
