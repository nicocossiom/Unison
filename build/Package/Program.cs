using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;

namespace Unison.Package;

/// <summary>
/// <c>package-studio [--host-only | --studio-only] [--fast]</c>: Unison Studio's installer,
/// self-contained, with the host it copies to computers and the <c>unison</c> command line beside it; and the
/// host's own installer, for computers that keep a host installed. The installers are described in
/// <c>unison-setup.json</c> and made by Velopack. Each app has the version of its own project, and each installer
/// the version of its app.
/// </summary>
/// <remarks><c>--fast</c> leaves out compiling ahead of time, for trying a build here; releases are built without it.</remarks>
internal static partial class Program
{
    private static int Main(string[] args)
    {
        try
        {
            string root = FindRoot();
            // The NativeAOT linker discovery script invokes vswhere by name outside a developer shell.
            string installerPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft Visual Studio",
                "Installer"
            );
            if (File.Exists(Path.Combine(installerPath, "vswhere.exe")))
                Environment.SetEnvironmentVariable("PATH", installerPath + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            if (args.Contains("--avalonia-host") || args.Contains("--avalonia-host-native") || args.Contains("--avalonia-host-managed"))
            {
                if (args.Length != 1)
                    throw new InvalidOperationException("Use --avalonia-host or --avalonia-host-managed on its own.");
                PackageAvaloniaHost(root, native: !args.Contains("--avalonia-host-managed"));
                return 0;
            }
            bool hostOnly = args.Contains("--host-only");
            bool studioOnly = args.Contains("--studio-only");
            bool fast = args.Contains("--fast");
            string studio = VersionOf(root, StudioProject);
            string host = VersionOf(root, HostProject);
            // unison-setup.json takes the apps from here.
            string stage = Path.Combine(root, "artifacts", "studio", "staging");
            string app = Path.Combine(stage, "app");
            if (Directory.Exists(stage))
                Directory.Delete(stage, true);
            Directory.CreateDirectory(app);
            string server = Path.Combine(app, "server");

            string[] common = ["-p:DebugType=none", "--nologo", "-v", "q"];
            if (!hostOnly)
            {
                // Studio carries the command line beside it and the server program in server\: each compiled ahead of
                // time, a program of its own.
                string[] publish = fast ? [.. common, "-p:PublishAot=false"] : common;
                Publish(root, StudioProject, "net10.0-windows10.0.19041.0", app, publish);
                Publish(root, CliProject, "net10.0", app, publish);
                foreach (
                    var worker in new[]
                    {
                        "net48/FormRenderer.exe",
                        "net48/NativeRenderer.exe",
                        "net48/NativeRenderer.exe.config",
                        "net10.0-windows/FormRenderer.exe",
                        "net10.0-windows/FormRenderer.runtimeconfig.json",
                    }
                )
                {
                    string file = Path.Combine(app, "renderer", worker);
                    if (!File.Exists(file))
                        throw new FileNotFoundException("Missing WinForms renderer", file);
                }
                Publish(root, ServerProject, "net10.0", server, publish);
                // Compiled ahead of time, a program can build and still fail where reflection was trimmed away.
                CheckVersion(Path.Combine(app, "unison.exe"), VersionOf(root, CliProject));
                CheckVersion(Path.Combine(server, "Unison.Server.exe"), VersionOf(root, ServerProject));
            }
            // The server copies its incremental Host output. Replace it with a fresh build so
            // obsolete assemblies from earlier builds cannot enter either installer.
            string hostStage = Path.Combine(server, "host");
            if (Directory.Exists(hostStage))
                Directory.Delete(hostStage, true);
            Run(root, "dotnet", ["build", HostProject, "-c", "Release", "-o", hostStage, .. common]);
            foreach (
                string file in Directory
                    .EnumerateFiles(app, "*", SearchOption.AllDirectories)
                    .Where(file => Path.GetExtension(file) is ".pdb" or ".xml")
                    .ToList()
            )
                File.Delete(file);

            Run(root, "dotnet", ["tool", "restore"]);
            using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "unison-setup.json")));
            foreach (var item in config.RootElement.GetProperty("installers").EnumerateArray())
            {
                var installer = item.Deserialize<Installer>(JsonSerializerOptions.Web)!;
                bool isStudio = installer.Id == "Unison.Studio";
                if (isStudio ? hostOnly : studioOnly)
                    continue;
                PackInstaller(root, installer, isStudio ? studio : host);
            }
            return 0;
        }
        catch (Exception exception)
            when (exception
                    is IOException
                        or InvalidOperationException
                        or UnauthorizedAccessException
                        or System.ComponentModel.Win32Exception
            )
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private sealed record Installer(
        string Id,
        string Title,
        string Folder,
        string Exe,
        string Icon,
        string Shortcuts,
        string Output,
        string[]? Vpk = null
    );

    private static void PackInstaller(string root, Installer app, string version)
    {
        string output = Path.GetFullPath(app.Output, root);
        string release = Path.Combine(output, "release");
        // Never mix another product's packages into the update feed.
        if (
            Directory.Exists(release)
            && Directory
                .EnumerateFiles(release, "*.nupkg")
                .Any(file => !Path.GetFileName(file).StartsWith(app.Id + "-", StringComparison.OrdinalIgnoreCase))
        )
            release = Path.Combine(output, app.Id + "-release");

        Run(
            root,
            "dotnet",
            [
                "vpk",
                "pack",
                "--runtime",
                app.Id == "Unison.Host" ? "win-x86" : "win-x64",
                "--packId",
                app.Id,
                "--packAuthors",
                XDocument.Load(Path.Combine(root, "Directory.Build.props")).Descendants("Authors").Single().Value,
                "--packTitle",
                app.Title,
                "--packVersion",
                version,
                "--packDir",
                app.Folder,
                "--mainExe",
                app.Exe,
                "--icon",
                app.Icon,
                "--shortcuts",
                app.Shortcuts,
                "--outputDir",
                release,
                .. app.Vpk ?? [],
            ]
        );
        File.Copy(Path.Combine(release, app.Id + "-win-Setup.exe"), Path.Combine(output, app.Id + "-Setup.exe"), true);
    }

    private static void Publish(string root, string project, string framework, string output, string[] common) =>
        Run(
            root,
            "dotnet",
            [
                "publish",
                project,
                "-c",
                "Release",
                "-f",
                framework,
                "-r",
                "win-x64",
                "--self-contained",
                "-p:SatelliteResourceLanguages=\"en;es\"",
                "-o",
                output,
                .. common,
            ]
        );

    /// <summary>Runs a program built and checks it says its version.</summary>
    private static void CheckVersion(string program, string version)
    {
        ProcessStartInfo start = new(program, "--version") { UseShellExecute = false, RedirectStandardOutput = true };
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        string said = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !said.Contains(version, StringComparison.Ordinal))
            throw new InvalidOperationException($"{Path.GetFileName(program)} --version ended with code {process.ExitCode}: {said.Trim()}");
    }

    private static void Run(string folder, string program, IEnumerable<string> arguments)
    {
        ProcessStartInfo start = new(program) { WorkingDirectory = folder, UseShellExecute = false };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"{program} {string.Join(' ', start.ArgumentList.Take(3))} failed with exit code {process.ExitCode}."
            );
    }

    private static readonly string StudioProject = Path.Combine("src", "apps", "Studio", "Desktop", "Unison.Studio.Desktop.csproj");
    private static readonly string CliProject = Path.Combine("src", "apps", "Cli", "Unison.Cli.csproj");
    private static readonly string ServerProject = Path.Combine("src", "apps", "Server", "Unison.Server.csproj");
    private static readonly string HostProject = Path.Combine("src", "apps", "Host", "Unison.Host.csproj");

    /// <summary>The version a project sets for itself.</summary>
    private static string VersionOf(string root, string project) =>
        XDocument.Load(Path.Combine(root, project)).Descendants("Version").First().Value.Trim();

    private static string FindRoot()
    {
        for (DirectoryInfo? folder = new(Environment.CurrentDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Unison.slnx")))
                return folder.FullName;
        }
        throw new InvalidOperationException("Run it inside the unison repository.");
    }
}
