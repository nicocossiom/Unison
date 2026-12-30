using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Protocol;

namespace Unison.Client;

/// <summary>One check of a test project before it is built.</summary>
/// <param name="Subject">What was checked: the toolchain, the project, or an app.</param>
/// <param name="Passed">Whether it can be built as far as this check goes.</param>
/// <param name="Message">What was found; when it did not pass, what is missing and how to fix it.</param>
public sealed record TestProjectCheck(string Subject, bool Passed, string Message);

/// <summary>A test project built into a suite's bundle.</summary>
/// <param name="Bundle">The bundle, at its start.</param>
/// <param name="Tests">Its tests.</param>
/// <param name="Name">The suite's name: the project's assembly.</param>
public sealed record BuiltSuite(MemoryStream Bundle, TestManifest Tests, string Name);

/// <summary>
/// Test projects built into suites, as the command line's <c>test</c> and the desktop Studio do: checks of what a build
/// needs, then the build of the project and of the apps it names with <c>UnisonApp</c> items, into a bundle.
/// </summary>
/// <param name="dotnet">The <c>dotnet</c> program to run.</param>
public sealed class TestProjects(string dotnet = "dotnet")
{
    private const string TestingName = "Unison.Testing";

    /// <summary>The projects a test project in this repository references instead of the Testing package.</summary>
    private static readonly string[] DriverProjects = ["Unison.Driver", TestingName];
    private const string GeneratorsName = "Unison.Driver.Generators";
    private const string Toolchain = "Toolchain";
    private const string Project = "Test project";

    /// <summary>What a project of another test framework is told.</summary>
    public const string TestFrameworkNotSupported =
        "An xUnit, NUnit or MSTest project is not supported; write the tests as [UnisonTest] in a program (dotnet new unison-uitest).";

    private static bool IsTestFrameworkProject(JsonElement found) =>
        string.Equals(Property(found, "IsTestProject"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Checks that a project can be built into a suite: the .NET SDK and workloads its frameworks need, that it is a UI
    /// automation test project of a kind servers run, and that the apps it names exist.
    /// </summary>
    public async Task<IReadOnlyList<TestProjectCheck>> CheckAsync(string project, CancellationToken cancellation = default)
    {
        List<TestProjectCheck> checks = [];
        string file = Path.GetFileName(project);
        if (!File.Exists(project))
        {
            checks.Add(new TestProjectCheck(Project, false, $"{project} does not exist."));
            return checks;
        }

        string sdks;
        try
        {
            sdks = await CaptureAsync(["--list-sdks"], null, cancellation).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
            checks.Add(new TestProjectCheck(Toolchain, false, "The .NET SDK is not installed. Install it from https://dot.net."));
            return checks;
        }
        if (Sdks(sdks).Count == 0)
        {
            checks.Add(
                new TestProjectCheck(
                    Toolchain,
                    false,
                    "dotnet is installed but has no SDK, only runtimes. Install the .NET SDK from https://dot.net."
                )
            );
            return checks;
        }
        string chosen;
        try
        {
            chosen = (await CaptureAsync(["--version"], Path.GetDirectoryName(project), cancellation).ConfigureAwait(false)).Trim();
        }
        catch (InvalidOperationException exception)
        {
            checks.Add(
                new TestProjectCheck(
                    Toolchain,
                    false,
                    $"No installed SDK matches the global.json over {file}. Install the version it asks for, or change it. {exception.Message}"
                )
            );
            return checks;
        }

        JsonElement found;
        try
        {
            found = await EvaluateAsync(
                    project,
                    ["TargetFramework", "TargetFrameworks", "OutputType", "IsTestProject", "UseMaui"],
                    ["UnisonApp", "ProjectReference", "PackageReference", "Compile"],
                    cancellation
                )
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            checks.Add(new TestProjectCheck(Project, false, $"{file} could not be read: {exception.Message}"));
            return checks;
        }

        List<string> frameworks = Frameworks(found);
        List<string> workloads = WorkloadsOf(frameworks, Property(found, "UseMaui"));
        List<string> appTargets = [];
        List<TestProjectCheck> apps = [];
        foreach (JsonElement item in Items(found, "UnisonApp"))
        {
            string source = Metadata(item, "SourceDirectory");
            string declaration = Metadata(item, "Project");
            string path =
                source != "" || declaration != ""
                    ? Path.GetFullPath(source != "" ? source : declaration, Path.GetDirectoryName(Path.GetFullPath(project))!)
                    : item.GetProperty("FullPath").GetString()!;
            string name =
                source != "" || declaration != "" ? Metadata(item, "Identity")
                : Metadata(item, "Name") is { Length: > 0 } given ? given
                : Path.GetFileNameWithoutExtension(path);
            string subject = "App " + name;
            if (source != "")
                apps.Add(new(subject, Directory.Exists(path) && File.Exists(Path.Combine(path, Metadata(item, "Executable"))), path));
            else if (!File.Exists(path))
                apps.Add(new TestProjectCheck(subject, false, $"{path} does not exist. Fix the UnisonApp item's path in {file}."));
            else if (!path.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
                apps.Add(new TestProjectCheck(subject, true, $"{Path.GetFileName(path)}, with its folder."));
            else
            {
                try
                {
                    JsonElement app = await EvaluateAsync(path, ["TargetFramework", "TargetFrameworks", "UseMaui"], [], cancellation)
                        .ConfigureAwait(false);
                    List<string> appFrameworks = Metadata(item, "Framework") is { Length: > 0 } framework ? [framework] : Frameworks(app);
                    appTargets.AddRange(appFrameworks);
                    workloads.AddRange(WorkloadsOf(appFrameworks, Property(app, "UseMaui")));
                    apps.Add(new TestProjectCheck(subject, true, $"{Path.GetFileName(path)} ({string.Join(", ", appFrameworks)})."));
                }
                catch (InvalidOperationException exception)
                {
                    apps.Add(new TestProjectCheck(subject, false, $"{Path.GetFileName(path)} could not be read: {exception.Message}"));
                }
            }
        }

        string? missingSdk = SdkProblem(chosen, frameworks.Concat(appTargets));
        List<string> missingWorkloads = [];
        if (workloads.Count > 0)
        {
            string installed = await CaptureAsync(["workload", "list"], Path.GetDirectoryName(project), cancellation).ConfigureAwait(false);
            missingWorkloads = [.. workloads.Distinct().Where(workload => !Installed(installed, workload))];
        }
        checks.Add(
            missingSdk is not null ? new TestProjectCheck(Toolchain, false, missingSdk)
            : missingWorkloads.Count > 0
                ? new TestProjectCheck(
                    Toolchain,
                    false,
                    $"The workload{(missingWorkloads.Count == 1 ? "" : "s")} {string.Join(", ", missingWorkloads)} {(missingWorkloads.Count == 1 ? "is" : "are")} missing. Install with: dotnet workload install {string.Join(" ", missingWorkloads)}"
                )
            : new TestProjectCheck(Toolchain, true, $".NET SDK {chosen}.")
        );
        checks.Add(Kind(file, found));
        checks.AddRange(apps);
        return checks;
    }

    /// <summary>
    /// What an SDK lacks to build frameworks: null when it builds them all. .NET Framework and .NET Standard build with
    /// any; .NET 5 and later need an SDK of that version or newer.
    /// </summary>
    /// <param name="sdk">The SDK's version, as <c>dotnet --version</c> says it.</param>
    /// <param name="frameworks">The target frameworks.</param>
    public static string? SdkProblem(string sdk, IEnumerable<string> frameworks)
    {
        int have = int.TryParse(sdk.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major) ? major : 0;
        int need = frameworks.Select(MajorOf).DefaultIfEmpty(0).Max();
        return need > have
            ? $"It needs .NET {need}, and the SDK it builds with is {sdk}. Install the .NET {need} SDK from https://dot.net."
            : null;
    }

    /// <summary>Whether a project is a UI automation test project of a kind servers run, and which.</summary>
    private static TestProjectCheck Kind(string file, JsonElement found)
    {
        List<JsonElement> projects = Items(found, "ProjectReference");
        bool driverProject = projects.Any(item => DriverProjects.Contains(Metadata(item, "Filename"), StringComparer.OrdinalIgnoreCase));
        bool driverPackage = Items(found, "PackageReference")
            .Any(item => string.Equals(Metadata(item, "Identity"), TestingName, StringComparison.OrdinalIgnoreCase));
        string output = Property(found, "OutputType");
        bool program = string.Equals(output, "Exe", StringComparison.OrdinalIgnoreCase);

        List<string> problems = [];
        if (!driverProject && !driverPackage)
            problems.Add(
                $"{file} does not reference {TestingName}, so it is not a UI automation test project. Add it as a PackageReference."
            );
        if (IsTestFrameworkProject(found))
            problems.Add(TestFrameworkNotSupported);
        else if (!program)
            problems.Add(
                (
                    string.Equals(output, "WinExe", StringComparison.OrdinalIgnoreCase)
                        ? "It is an app (OutputType WinExe)."
                        : "It is a class library."
                ) + " A suite is a program (OutputType Exe)."
            );
        if (problems.Count > 0)
            return new TestProjectCheck(Project, false, string.Join(" ", problems));

        bool declared = Items(found, "Compile").Any(item => Calls(item.GetProperty("FullPath").GetString()!));
        if (!declared)
            return new TestProjectCheck(Project, true, "A program: one test, passed when it ends with exit code 0.");
        if (driverProject && !projects.Any(item => Metadata(item, "Filename").Equals(GeneratorsName, StringComparison.OrdinalIgnoreCase)))
            return new TestProjectCheck(
                Project,
                false,
                $"It declares Unison tests but does not reference {GeneratorsName}, which lists them at build time. Add it as a ProjectReference with OutputItemType=\"Analyzer\" and ReferenceOutputAssembly=\"false\"."
            );
        return new TestProjectCheck(Project, true, "Declared Unison tests.");
    }

    /// <summary>Whether a source file runs declared tests.</summary>
    private static bool Calls(string source)
    {
        try
        {
            if (!File.Exists(source))
                return false;
            string text = File.ReadAllText(source);
            return text.Contains("UnisonTestApp.RunAsync", StringComparison.Ordinal)
                || text.Contains("UnisonTests.RunAsync", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>The SDK versions <c>dotnet --list-sdks</c> lists.</summary>
    private static List<string> Sdks(string listed) =>
        [.. listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.Split(' ')[0])];

    private static List<string> Frameworks(JsonElement found) =>
        Property(found, "TargetFramework") is { Length: > 0 } single
            ? [single]
            : [.. Property(found, "TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>The .NET version a framework needs, such as 10 for <c>net10.0-windows</c>; 0 for .NET Framework and .NET Standard.</summary>
    private static int MajorOf(string framework)
    {
        if (!framework.StartsWith("net", StringComparison.OrdinalIgnoreCase) || !framework.Contains('.'))
            return 0;
        string version = framework[3..].Split('-')[0];
        return int.TryParse(version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major) && major >= 5
            ? major
            : 0;
    }

    /// <summary>The workloads frameworks need: those of phones, Macs and browsers; MAUI's when it is used.</summary>
    private static List<string> WorkloadsOf(IEnumerable<string> frameworks, string useMaui)
    {
        List<string> workloads = [];
        foreach (string framework in frameworks)
        {
            string platform = framework.Contains('-') ? framework[(framework.IndexOf('-') + 1)..].ToLowerInvariant() : "";
            string? workload =
                platform.StartsWith("android", StringComparison.Ordinal) ? "android"
                : platform.StartsWith("ios", StringComparison.Ordinal) ? "ios"
                : platform.StartsWith("maccatalyst", StringComparison.Ordinal) ? "maccatalyst"
                : platform.StartsWith("macos", StringComparison.Ordinal) ? "macos"
                : platform.StartsWith("tvos", StringComparison.Ordinal) ? "tvos"
                : platform.StartsWith("browser", StringComparison.Ordinal) ? "wasm-tools"
                : null;
            if (workload is not null)
                workloads.Add(workload);
        }
        if (string.Equals(useMaui, "true", StringComparison.OrdinalIgnoreCase))
            workloads.Add("maui");
        return workloads;
    }

    /// <summary>Whether <c>dotnet workload list</c> shows a workload, or one that includes it (maui-windows for maui).</summary>
    private static bool Installed(string listed, string workload) =>
        listed
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ')[0])
            .Any(id =>
                id.Equals(workload, StringComparison.OrdinalIgnoreCase) || id.StartsWith(workload + "-", StringComparison.OrdinalIgnoreCase)
            );

    /// <summary>
    /// Lists the tests in a project without building its <c>UnisonApp</c> projects or creating a bundle archive.
    /// </summary>
    public async Task<TestManifest> ListTestsAsync(string project, CancellationToken cancellation = default)
    {
        JsonElement found = await EvaluateAsync(project, ["IsTestProject", "OutputType", "AssemblyName"], [], cancellation)
            .ConfigureAwait(false);
        if (IsTestFrameworkProject(found))
            throw new InvalidOperationException(TestFrameworkNotSupported);
        string name = Property(found, "AssemblyName") is { Length: > 0 } assemblyName
            ? assemblyName
            : Path.GetFileNameWithoutExtension(project);
        if (!string.Equals(Property(found, "OutputType"), "Exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The test project must be a program (OutputType Exe).");

        string folder = CacheFolder(project, "list");
        Directory.CreateDirectory(folder);
        List<string> build = ["build", project, "-c", "Release", "-o", folder, "-v", "q", "--nologo"];
        int exit = await RunAsync(build, null, true, cancellation).ConfigureAwait(false);
        if (exit != 0)
            throw new InvalidOperationException($"The test project did not build (exit code {exit}).");
        string assembly = Path.Combine(folder, name + ".dll");
        TestManifest? built = File.Exists(assembly) ? SuiteBundle.ReadAssembly(assembly) : null;
        if (built?.Kind == SuiteKinds.Declared)
            return built;
        string program = OperatingSystem.IsWindows() ? name + ".exe" : name;
        return SuiteBundle.ProgramManifest(new BundleManifest(name, program, [], 120, SuiteKinds.Program, Source: project));
    }

    private static string CacheFolder(string project, string key)
    {
        string full = Path.GetFullPath(project);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{full}|{key}")))[..16].ToLowerInvariant();
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Unison",
            "Automation",
            "build-cache",
            hash
        );
        return root;
    }

    /// <summary>
    /// Builds a test project and makes its suite's bundle: declared tests and plain programs self-contained for the
    /// server's platform (or framework-dependent in a fresh folder when <paramref name="localFastPath"/>
    /// is enabled).
    /// </summary>
    public async Task<BuiltSuite> BuildAsync(
        string project,
        string platform,
        IReadOnlyList<string>? arguments = null,
        int timeoutMinutes = 120,
        Action<string>? step = null,
        Action<string>? output = null,
        CancellationToken cancellation = default,
        bool localFastPath = false
    )
    {
        JsonElement found = await EvaluateAsync(project, ["IsTestProject", "OutputType", "AssemblyName"], [], cancellation)
            .ConfigureAwait(false);
        if (IsTestFrameworkProject(found))
            throw new InvalidOperationException(TestFrameworkNotSupported);
        string name = Property(found, "AssemblyName") is { Length: > 0 } assemblyName
            ? assemblyName
            : Path.GetFileNameWithoutExtension(project);
        if (!string.Equals(Property(found, "OutputType"), "Exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The test project must be a program (OutputType Exe).");

        string folder = Directory.CreateTempSubdirectory("unison-test-").FullName;
        string appsFolder = folder + "-apps";
        string verbosity = output is null ? "q" : "m";
        try
        {
            step?.Invoke(
                localFastPath
                    ? $"Building {Path.GetFileName(project)} (local fast build)"
                    : $"Building {Path.GetFileName(project)} for {platform}"
            );
            List<string> publish = localFastPath
                ? ["publish", project, "-c", "Release", "-o", folder, "-p:DebugType=none", "-v", verbosity, "--nologo"]
                :
                [
                    "publish",
                    project,
                    "-c",
                    "Release",
                    "-r",
                    platform,
                    "--self-contained",
                    "-o",
                    folder,
                    "-p:DebugType=none",
                    "-v",
                    verbosity,
                    "--nologo",
                ];
            int exit = await RunAsync(publish, output, output is null, cancellation).ConfigureAwait(false);
            if (exit != 0)
                throw new InvalidOperationException($"The test project did not build (exit code {exit}).");
            string assembly = Path.Combine(folder, name + ".dll");
            TestManifest? built = File.Exists(assembly) ? SuiteBundle.ReadAssembly(assembly) : null;
            string program = platform.StartsWith("win", StringComparison.OrdinalIgnoreCase) ? name + ".exe" : name;
            if (!File.Exists(Path.Combine(folder, program)))
                throw new InvalidOperationException($"The build has no {program}.");
            string kind = built?.Kind == SuiteKinds.Declared ? SuiteKinds.Declared : SuiteKinds.Program;
            TestManifest? tests = kind == SuiteKinds.Declared ? built : null;
            List<BundleApp> apps = [];
            Dictionary<string, string> appFolders = new(StringComparer.OrdinalIgnoreCase);
            if (tests != null)
            {
                step?.Invoke("Preparing suite applications");
                string prepareAssembly = assembly;
                if (!localFastPath)
                {
                    // A server's self-contained program may target another OS or architecture.
                    string portable = folder + "-portable";
                    if (
                        await RunAsync(
                                ["build", project, "-c", "Release", "-o", portable, "-v", verbosity],
                                output,
                                output is null,
                                cancellation
                            )
                            .ConfigureAwait(false) != 0
                    )
                        throw new InvalidOperationException("The portable test program did not build.");
                    prepareAssembly = Path.Combine(portable, name + ".dll");
                }
                List<string> prepare = [prepareAssembly, "--prepare", appsFolder];
                if (!localFastPath)
                    prepare.Add(platform.StartsWith("win", StringComparison.OrdinalIgnoreCase) ? platform : "win-x64");
                if (await RunAsync(prepare, output, output is null, cancellation).ConfigureAwait(false) != 0)
                    throw new InvalidOperationException("The test program could not prepare its applications.");
                PreparedSuite prepared = PreparedSuite.Read(appsFolder);
                foreach (PreparedApp app in prepared.Apps)
                {
                    apps.Add(new(app.Name, app.Executable));
                    appFolders.Add(app.Name, prepared.Folder(app.Name));
                }
                File.Copy(Path.Combine(appsFolder, PreparedSuite.FileName), Path.Combine(folder, PreparedSuite.FileName));
                if (prepared.Dependencies.Count > 0)
                    Directory.Move(Path.Combine(appsFolder, "dependencies"), Path.Combine(folder, "dependencies"));
            }
            BundleManifest manifest = new(
                name,
                program,
                arguments ?? [],
                timeoutMinutes,
                kind,
                Source: project,
                Apps: apps.Count > 0 ? apps : null
            );
            tests ??= SuiteBundle.ProgramManifest(manifest);
            step?.Invoke("Packaging suite bundle");
            MemoryStream bundle = new();
            SuiteBundle.Write(folder, manifest, tests, bundle, appFolders);
            bundle.Position = 0;
            return new BuiltSuite(bundle, tests, name);
        }
        finally
        {
            foreach (string made in new[] { folder, appsFolder, folder + "-portable" })
            {
                try
                {
                    if (Directory.Exists(made))
                        Directory.Delete(made, true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    output?.Invoke($"Temporary folder still in use: {made}");
                }
            }
        }
    }

    public static string Newest(IReadOnlyList<string> frameworks) => UnisonAppContext.Newest(frameworks);

    /// <summary>Evaluates a project's properties and items with MSBuild.</summary>
    private async Task<JsonElement> EvaluateAsync(
        string project,
        IReadOnlyList<string> properties,
        IReadOnlyList<string> items,
        CancellationToken cancellation
    )
    {
        List<string> arguments = ["msbuild", project, .. properties.Select(property => "-getProperty:" + property)];
        arguments.AddRange(items.Select(item => "-getItem:" + item));
        using JsonDocument document = JsonDocument.Parse(await CaptureAsync(arguments, null, cancellation).ConfigureAwait(false));
        return document.RootElement.Clone();
    }

    private static string Property(JsonElement found, string name) =>
        found.TryGetProperty("Properties", out JsonElement properties) && properties.TryGetProperty(name, out JsonElement value)
            ? value.GetString() ?? ""
            : "";

    private static List<JsonElement> Items(JsonElement found, string name) =>
        found.TryGetProperty("Items", out JsonElement items)
        && items.TryGetProperty(name, out JsonElement list)
        && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray()]
            : [];

    private static string Metadata(JsonElement item, string key) =>
        item.TryGetProperty(key, out JsonElement value) ? value.GetString() ?? "" : "";

    private ProcessStartInfo Start(IReadOnlyList<string> arguments, bool redirect, string? folder)
    {
        ProcessStartInfo start = new(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            CreateNoWindow = redirect,
        };
        if (redirect)
            // Its first-run banner would only fill the log.
            start.Environment["DOTNET_NOLOGO"] = "1";
        if (folder is not null)
            start.WorkingDirectory = folder;
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>Runs dotnet and returns what it wrote; throws with what it said when it fails.</summary>
    private async Task<string> CaptureAsync(IReadOnlyList<string> arguments, string? folder, CancellationToken cancellation)
    {
        using Process process = Process.Start(Start(arguments, true, folder))!;
        using CancellationTokenRegistration stop = cancellation.Register(() => Stop(process));
        Task<string> error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        string output = await process.StandardOutput.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"dotnet {string.Join(" ", arguments)} failed (exit code {process.ExitCode}): {(await error.ConfigureAwait(false)).Trim()} {output.Trim()}"
            );
        return output;
    }

    /// <summary>Runs dotnet, its output to the console or line by line to <paramref name="lines"/>; its exit code.</summary>
    private async Task<int> RunAsync(IReadOnlyList<string> arguments, Action<string>? lines, bool console, CancellationToken cancellation)
    {
        using Process process = Process.Start(Start(arguments, !console, null))!;
        using CancellationTokenRegistration stop = cancellation.Register(() => Stop(process));
        if (!console)
            await Task.WhenAll(Pump(process.StandardOutput, lines), Pump(process.StandardError, lines)).ConfigureAwait(false);
        // Stopped, it is waited for: until it ends, its files are still open.
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return process.ExitCode;
    }

    private static async Task Pump(StreamReader reader, Action<string>? lines)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            lines?.Invoke(line);
    }

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already ended.
        }
    }
}
