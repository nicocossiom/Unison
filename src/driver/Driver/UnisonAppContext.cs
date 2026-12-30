using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Unison.Driver;

[AttributeUsage(AttributeTargets.Method)]
public sealed class UnisonPrepareAppAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

public sealed record UnisonBuildInfo(string TargetPath, string? Executable, string Framework);

public sealed partial class UnisonAppContext
{
    private readonly Dictionary<string, string> executableFrameworks = new(StringComparer.OrdinalIgnoreCase);

    internal UnisonAppContext(string project, string root, string configuration, string platform, string? runtime, CancellationToken token)
    {
        ProjectDirectory = project;
        Root = Directory.CreateDirectory(root).FullName;
        Configuration = configuration;
        Platform = platform;
        RuntimeIdentifier = runtime;
        Cancellation = token;
    }

    public string ProjectDirectory { get; }
    public string Root { get; }
    public CancellationToken Cancellation { get; }
    public string Configuration { get; set; }
    public string Platform { get; set; }
    public string? Framework { get; set; }

    /// <summary>Solution packages folder for classic projects using packages.config.</summary>
    public string? PackagesDirectory { get; set; }
    public string? RuntimeIdentifier { get; set; }
    public string? Executable { get; set; }
    public string? WorkingDirectory { get; set; }

    public void Log(string message) => Console.Error.WriteLine(message);

    public void CopyFile(string source, string? destination = null)
    {
        Cancellation.ThrowIfCancellationRequested();
        string file = Path.GetFullPath(source, ProjectDirectory);
        string target = PreparedSuite.Inside(Root, destination ?? Path.GetFileName(file));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target))
            File.SetAttributes(target, FileAttributes.Normal);
        File.Copy(file, target, true);
        File.SetAttributes(target, FileAttributes.Normal);
    }

    public void CopyDirectory(string source, string destination = ".")
    {
        string from = Path.GetFullPath(source, ProjectDirectory);
        string to = PreparedSuite.Inside(Root, destination);
        if (
            Path.GetRelativePath(from, to).Split(Path.DirectorySeparatorChar)[0] != ".."
            && !Path.IsPathRooted(Path.GetRelativePath(from, to))
        )
            throw new IOException($"Cannot stage {to} inside its source {from}.");
        Directory.CreateDirectory(to);
        foreach (string entry in Directory.EnumerateFileSystemEntries(from))
        {
            Cancellation.ThrowIfCancellationRequested();
            FileAttributes attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Cannot stage a link: {entry}");
            string relative = Path.Combine(destination, Path.GetFileName(entry));
            if (attributes.HasFlag(FileAttributes.Directory))
                CopyDirectory(entry, relative);
            else
                CopyFile(entry, relative);
        }
    }

    public Task<UnisonBuildInfo> BuildAsync(
        string project,
        string destination = ".",
        string? framework = null,
        string? platform = null,
        string? configuration = null
    ) => CompileAsync(project, destination, false, framework ?? Framework, platform ?? Platform, configuration ?? Configuration);

    public Task<UnisonBuildInfo> PublishAsync(
        string project,
        string destination = ".",
        string? framework = null,
        string? platform = null,
        string? configuration = null
    ) => CompileAsync(project, destination, true, framework ?? Framework, platform ?? Platform, configuration ?? Configuration);

    private async Task<UnisonBuildInfo> CompileAsync(
        string project,
        string destination,
        bool publish,
        string? framework,
        string platform,
        string configuration
    )
    {
        Cancellation.ThrowIfCancellationRequested();
        PreparedSuite.Inside(Root, destination);
        string path = Path.GetFullPath(project, ProjectDirectory);
        XElement xml = XElement.Load(path);
        bool legacy = xml.Attribute("Sdk") == null && !xml.Elements().Any(x => x.Name.LocalName == "Sdk" || x.Attribute("Sdk") != null);
        string engine = legacy ? await VisualStudioAsync() : "dotnet";
        string[] common =
        [
            .. legacy ? Array.Empty<string>() : new[] { "msbuild" },
            path,
            "-nologo",
            "-v:minimal",
            "-nr:false",
            "-p:Configuration=" + configuration,
            .. string.IsNullOrEmpty(platform) ? Array.Empty<string>() : new[] { "-p:Platform=" + platform },
        ];
        using TemporaryFolder work = new();
        string output = Path.Combine(work.Path, "out");
        string result = Path.Combine(work.Path, "result.json");
        async Task<JsonElement> Query(params string[] args)
        {
            await ProcessAsync(engine, [.. common, .. args, "-getResultOutputFile:" + result]);
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(result));
            return doc.RootElement.GetProperty("Properties").Clone();
        }

        if (!legacy && string.IsNullOrEmpty(framework))
        {
            JsonElement props = await Query("-getProperty:TargetFramework,TargetFrameworks");
            framework = props.GetProperty("TargetFramework").GetString();
            if (string.IsNullOrEmpty(framework))
                framework = Newest(props.GetProperty("TargetFrameworks").GetString()!.Split(';', StringSplitOptions.RemoveEmptyEntries));
        }
        // Classic ClickOnce Publish does not produce a deployable directory. Stage its normal build instead.
        publish &= !legacy;
        Log($"Preparing {path} ({configuration}, {platform}, {framework})");
        string[] rid =
            publish && RuntimeIdentifier != null && !framework!.StartsWith("net4", StringComparison.OrdinalIgnoreCase)
                ? ["-p:RuntimeIdentifier=" + RuntimeIdentifier, "-p:SelfContained=true"]
                : [];
        string[] packages =
            legacy && PackagesDirectory != null
                ? ["-p:RestoreRepositoryPath=" + Path.GetFullPath(PackagesDirectory, ProjectDirectory)]
                : [];
        await ProcessAsync(engine, [.. common, "-t:Restore", "-p:RestorePackagesConfig=true", .. packages, .. rid]);
        JsonElement built = await Query([
            publish ? "-t:Publish" : "-t:Build",
            .. legacy ? Array.Empty<string>() : new[] { "-p:TargetFramework=" + framework },
            .. rid,
            (publish ? "-p:PublishDir=" : "-p:OutDir=") + output + "/",
            "-getProperty:TargetPath,TargetFramework,TargetFrameworkVersion,TargetName,TargetExt,UseAppHost",
        ]);
        string target = built.GetProperty("TargetPath").GetString()!;
        string name = built.GetProperty("TargetName").GetString()!;
        if (!Directory.Exists(output) || !Directory.EnumerateFiles(output).Any())
            throw new IOException($"MSBuild produced no files for {project}.");
        string? exe = new[] { name + ".exe", name }.FirstOrDefault(file => File.Exists(Path.Combine(output, file)));
        if (!publish && !File.Exists(Path.Combine(output, Path.GetFileName(target))))
            throw new IOException($"MSBuild did not stage {target} in {output}.");
        CopyDirectory(output, destination);
        string? relative = exe == null ? null : Path.Combine(destination, exe);
        string targetFramework = legacy ? built.GetProperty("TargetFrameworkVersion").GetString()! : framework!;
        if (relative != null)
            RegisterExecutable(relative, targetFramework);
        return new(
            Path.Combine(destination, Path.GetFileName(target)),
            relative,
            targetFramework
        );
    }

    internal void RegisterExecutable(string relative, string framework)
    {
        executableFrameworks[PreparedSuite.Inside(Root, relative)] = framework;
        Executable ??= relative;
    }

    private async Task<string> VisualStudioAsync()
    {
        if (Environment.GetEnvironmentVariable("UNISON_MSBUILD") is { Length: > 0 } custom)
            return custom;
        string vswhere = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio",
            "Installer",
            "vswhere.exe"
        );
        string found = await ProcessAsync(
            vswhere,
            ["-latest", "-products", "*", "-requires", "Microsoft.Component.MSBuild", "-find", @"MSBuild\Current\Bin\MSBuild.exe"]
        );
        return found.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
            ?? throw new InvalidOperationException("Set UNISON_MSBUILD to Visual Studio MSBuild 17.8 or newer.");
    }

    private async Task<string> ProcessAsync(string file, string[] arguments)
    {
        Cancellation.ThrowIfCancellationRequested();
        ProcessStartInfo start = new(file)
        {
            WorkingDirectory = ProjectDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in arguments)
            start.ArgumentList.Add(arg);
        using Process process = Process.Start(start)!;
        using var stop = Cancellation.Register(() =>
        {
            try
            {
                process.Kill(true);
            }
            catch (InvalidOperationException) { }
        });
        Task<string> error = process.StandardError.ReadToEndAsync();
        string text = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Cancellation.ThrowIfCancellationRequested();
        string diagnostics = text + await error;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{file} failed ({process.ExitCode}): {diagnostics}");
        if (diagnostics.Length > 0)
            Log(diagnostics);
        return text;
    }

    public static string Newest(IReadOnlyList<string> frameworks) =>
        frameworks
            .OrderBy(framework =>
            {
                string name = framework.Split('-')[0].ToLowerInvariant();
                if (name.StartsWith("netcoreapp", StringComparison.Ordinal) && Version.TryParse(name[10..], out Version? core))
                    return (1, core);
                if (
                    name.StartsWith("net", StringComparison.Ordinal)
                    && name.Contains('.')
                    && Version.TryParse(name[3..], out Version? modern)
                )
                    return (1, modern);
                if (
                    name.StartsWith("net", StringComparison.Ordinal)
                    && name[3..].All(char.IsDigit)
                    && Version.TryParse(string.Join('.', name[3..].ToCharArray()), out Version? classic)
                )
                    return (0, classic);
                return (-1, new Version(0, 0));
            })
            .Last();
}
