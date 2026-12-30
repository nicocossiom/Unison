using System.Diagnostics;
using Unison.Driver;

namespace Unison.Studio.UiTests;

/// <summary>The programs the build put beside the tests: the apps of the project's UnisonApp items and the command line.</summary>
internal static class Programs
{
    [UnisonPrepareApp("studio")]
    public static async Task PrepareStudio(UnisonAppContext app)
    {
        await app.BuildAsync("../../src/apps/Studio/Desktop/Unison.Studio.Desktop.csproj");
    }

    public static string Executable(string app) => Computer.AppExecutable(app);

    /// <summary><c>unison</c>, which the Studio's build puts beside it.</summary>
    public static string CommandLine => Path.Combine(Path.GetDirectoryName(Executable("studio"))!, "unison.exe");

    /// <summary>The server program, in the <c>server</c> folder beside the Studio, which its local server runs.</summary>
    public static string ServerProgram =>
        Path.Combine(Path.GetDirectoryName(Executable("studio"))!, "server", "Unison.Server.exe");

    /// <summary>Runs <c>unison</c> with a Studio's data folder and fails with what it wrote unless it succeeds.</summary>
    public static async Task<string> RunCommandLineAsync(StudioHome home, params string[] arguments)
    {
        ProcessStartInfo start = new(CommandLine)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment[StudioHome.Variable] = home.Folder;
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string said = await output + await errors;
        if (process.ExitCode != 0)
            Check.Fail($"unison {string.Join(' ', arguments)} ended with {process.ExitCode}: {said}");
        return said;
    }

    /// <summary>
    /// The sample suite, bundled as a server keeps it: <c>StudioSampleSuite</c> with the Avalonia sample it tests. Made
    /// again only when either was built since.
    /// </summary>
    public static async Task<string> SampleSuiteAsync(StudioHome home)
    {
        string bundle = Path.Combine(Path.GetTempPath(), "unison-studio-uitests", "StudioSampleSuite.zip");
        DateTime built = new[] { Executable("sample-suite"), Executable("sample") }.Max(File.GetLastWriteTimeUtc);
        if (!File.Exists(bundle) || File.GetLastWriteTimeUtc(bundle) < built)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
            string suite = Executable("sample-suite");
            string sample = Path.Combine(Path.GetDirectoryName(bundle)!, "sample");
            CopyForThisComputer(Path.GetDirectoryName(Executable("sample"))!, sample);
            await RunCommandLineAsync(
                home,
                "bundle",
                Path.GetDirectoryName(suite)!,
                "--program",
                Path.GetFileName(suite),
                "--name",
                SampleSuite.Name,
                "--app",
                $"sample={Path.Combine(sample, Path.GetFileName(Executable("sample")))}",
                "--output",
                bundle
            );
        }
        return bundle;
    }

    /// <summary>A built app's folder without what this computer does not need: other platforms' libraries and symbols.</summary>
    private static void CopyForThisComputer(string from, string to)
    {
        if (Directory.Exists(to))
            Directory.Delete(to, recursive: true);
        string runtimes = Path.Combine(from, "runtimes") + Path.DirectorySeparatorChar;
        string own =
            Path.Combine(runtimes, System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier) + Path.DirectorySeparatorChar;
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            if (
                file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                || (
                    file.StartsWith(runtimes, StringComparison.OrdinalIgnoreCase)
                    && !file.StartsWith(own, StringComparison.OrdinalIgnoreCase)
                )
            )
                continue;
            string copy = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
    }

    /// <summary>Sends the sample suite to a Studio's local server, as a tester's build would.</summary>
    public static async Task AddSampleSuiteAsync(StudioHome home) =>
        await RunCommandLineAsync(home, "submit", await SampleSuiteAsync(home), "--server", home.ServerFolder, "--this", "--plan");

    /// <summary>Ends the local servers a Studio of these tests started: those running from the Studio's own build.</summary>
    public static void StopLocalServers()
    {
        foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ServerProgram)))
        {
            using (process)
            {
                if (SameFile(process, ServerProgram))
                    process.Kill(entireProcessTree: true);
            }
        }
    }

    private static bool SameFile(Process process, string path)
    {
        try
        {
            return string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

/// <summary>What the sample suite holds.</summary>
internal static class SampleSuite
{
    public const string Name = "StudioSampleSuite";
    public const string GreetsByName = "Greets by name";
    public const string StartsUngreeted = "Starts ungreeted";
    public const string SaysGoodbye = "Says goodbye";
}
