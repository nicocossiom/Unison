using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Unison.Machine;
using Microsoft.Win32;

namespace Unison.Host;

/// <summary>
/// How the host is installed: by its installer (Velopack's layout, the program in <c>current</c> beside
/// <c>Update.exe</c>), and whether it starts when the user signs in (an entry of the user's Run key, so that it runs in
/// the user's desktop session).
/// </summary>
internal static class Installed
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
#if NETFRAMEWORK
    private const string RunValue = "Unison Host";
    private static string Executable => Application.ExecutablePath;
#else
    private const string RunValue = "Unison Host (Avalonia)";
    private static string Executable => Environment.ProcessPath!;
#endif

    /// <summary>Takes the lock within the time; one left by a host that ended without letting it go counts as taken.</summary>
    internal static bool Take(Mutex mutex, TimeSpan within)
    {
        try
        {
            return mutex.WaitOne(within);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    /// <summary>Whether this program is the one its installer put in place.</summary>
    public static bool ByInstaller
    {
        get
        {
            string folder = Path.GetDirectoryName(Executable)!;
            string? root = Path.GetDirectoryName(folder);
            return string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase)
                && root is not null
                && File.Exists(Path.Combine(root, "Update.exe"));
        }
    }

    /// <summary>Whether this program starts when the user signs in.</summary>
    public static bool StartsAtSignIn
    {
        get
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string command && command.IndexOf(Executable, StringComparison.OrdinalIgnoreCase) >= 0;
        }
        set
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value)
                key.SetValue(RunValue, $"\"{Executable}\"");
            else if (StartsAtSignIn)
                key.DeleteValue(RunValue);
            HostLog.Write(value ? "Starts at sign-in" : "No longer starts at sign-in");
        }
    }

    /// <summary>
    /// Answers the installer's calls (<c>--veloapp-install</c>, <c>--veloapp-uninstall</c> and the others): starting at
    /// sign-in from the installation on, and no longer once removed. Whether the arguments were one.
    /// </summary>
    public static bool AnswerInstaller(string[] args)
    {
        if (args.Length == 0 || !args[0].StartsWith("--veloapp-", StringComparison.Ordinal))
            return false;
        try
        {
            if (args[0] == "--veloapp-install")
                StartsAtSignIn = true;
            else if (args[0] == "--veloapp-uninstall")
                StartsAtSignIn = false;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            HostLog.Write($"The Run key could not be changed: {exception.Message}");
        }
        return true;
    }

    /// <summary>Starts this program again with the same arguments, as administrator when asked; false when Windows was refused.</summary>
    public static bool StartAgain(bool elevated)
    {
        string arguments = Programs.CommandLine(Environment.GetCommandLineArgs().Skip(1));
        ProcessStartInfo start = new(Executable, arguments)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(Executable)!,
        };
        if (elevated)
            start.Verb = "runas";
        try
        {
            Process.Start(start)?.Dispose();
            return true;
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            HostLog.Write($"Not started again: {exception.Message}");
            return false;
        }
    }
}
