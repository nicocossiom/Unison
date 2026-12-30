using System;
using System.IO;

namespace Unison.Client;

/// <summary>
/// Where the Studio, the command line and their local server keep a person's data: settings, servers known, the local
/// server's suites and runs. <c>%LocalAppData%\Unison\Automation</c>, or the folder <c>UNISON_HOME</c> names, so
/// that a Studio under test keeps apart from the person's own.
/// </summary>
public static class AutomationHome
{
    /// <summary>The variable that names another folder.</summary>
    public const string Variable = "UNISON_HOME";

    /// <summary>The folder.</summary>
    public static string Folder { get; } =
        Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } given
            ? Path.GetFullPath(given)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unison", "Automation");

    /// <summary>Whether the variable names another folder than the person's own.</summary>
    public static bool IsOwn => Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 };
}
