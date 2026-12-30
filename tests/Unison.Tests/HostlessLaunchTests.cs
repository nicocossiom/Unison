using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Xunit;

namespace Unison.Tests;

public sealed class HostlessLaunchTests
{
    [Fact]
    public async Task Compiled_suite_prepares_and_launches_its_sample_by_name()
    {
        DirectoryInfo output = new(AppContext.BaseDirectory);
        string root = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        string program = Path.Combine(root, "samples", "SampleUiTests", "bin", output.Parent.Name, "net10.0", "SampleUiTests.dll");
        using TemporaryFolder folder = new();
        PreparedSuite.Current.Value = await PreparedSuite.PrepareAsync(Assembly.LoadFrom(program), folder.Path, null, default);
        await using AutomationSession session = new();
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ThisComputer.LaunchAsync("nowhere"));
        await using AutomatedApp app = await session.ThisComputer.LaunchAsync("Sample");
        Assert.True(app.Connected);
        Assert.True(app.Launched);
    }

    [Theory]
    [InlineData("../bad")]
    [InlineData("here/../../bad")]
    [InlineData(@"..\bad")]
    [InlineData(@"C:\bad")]
    [InlineData("a:stream")]
    [InlineData("/bad")]
    public void Preparation_rejects_non_portable_paths(string path) =>
        Assert.Throws<InvalidDataException>(() => PreparedSuite.ValidateRelative(path));

    [Fact]
    public async Task Preparation_honours_cancellation_and_requires_a_clean_destination()
    {
        using TemporaryFolder work = new();
        string file = Path.Combine(work.Path, "keep");
        File.WriteAllText(file, "unchanged");
        Assembly assembly = typeof(HostlessLaunchTests).Assembly;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            PreparedSuite.PrepareAsync(assembly, work.Path, null, new CancellationToken(true))
        );
        await Assert.ThrowsAsync<IOException>(() => PreparedSuite.PrepareAsync(assembly, work.Path, null, default));
        Assert.Equal("unchanged", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(work.Path, PreparedSuite.FileName)));
    }

    [Fact]
    public void Runtime_follows_the_selected_build_in_a_shared_folder()
    {
        using TemporaryFolder work = new();
        UnisonAppContext app = new(work.Path, Path.Combine(work.Path, "stage"), "Debug", "AnyCPU", null, default);
        Directory.CreateDirectory(Path.Combine(app.Root, "tools"));
        foreach (string exe in new[] { "tools/Main App.exe", "tools/Other.exe" })
            File.WriteAllText(Path.Combine(app.Root, exe), "");
        app.RegisterExecutable(Path.Combine("tools", "Main App.exe"), "v4.8");
        app.RegisterExecutable("tools/Other.exe", "net10.0-windows");
        app.WorkingDirectory = ".";
        app.Executable = "tools/Other.exe";
        var modern = app.ResolveAutomationRuntime();
        Assert.Equal("net10.0-windows", modern.Framework);
        app.Executable = "tools/Main App.exe";
        var classic = app.ResolveAutomationRuntime();
        Assert.Equal("net48", classic.Framework);
        Assert.Equal("tools", classic.Destination);
        Assert.NotEqual(modern.Hash, classic.Hash);
    }

    [Fact]
    public async Task Copied_runtime_requires_a_staged_executable_and_supported_framework()
    {
        using TemporaryFolder work = new();
        UnisonAppContext app = new(work.Path, Path.Combine(work.Path, "stage"), "Debug", "AnyCPU", null, default);
        await Assert.ThrowsAsync<InvalidOperationException>(app.IncludeAutomationDependenciesAsync);
        app.Executable = "App.exe";
        await Assert.ThrowsAsync<FileNotFoundException>(app.IncludeAutomationDependenciesAsync);
        File.WriteAllText(Path.Combine(app.Root, app.Executable), "");
        await Assert.ThrowsAsync<InvalidOperationException>(app.IncludeAutomationDependenciesAsync);
        app.Framework = "net8.0-windows";
        await Assert.ThrowsAsync<NotSupportedException>(app.IncludeAutomationDependenciesAsync);
        app.Framework = "net48";
        Assert.Equal(".", app.ResolveAutomationRuntime().Destination);
    }

    [Fact]
    public async Task Runtime_requires_pinned_integrity_and_reuses_the_verified_cache_offline()
    {
        using TemporaryFolder work = new();
        string path = Path.Combine(work.Path, "offline.zip");
        using (ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var file = archive.CreateEntry("Automation/runtime.sha256").Open())
                file.Write(Guid.NewGuid().ToByteArray());
            archive.CreateEntry("Automation/Unison.Runtime.WinForms.dll");
            archive.CreateEntry("Automation/cs/Example.resources.dll");
        }
        UnisonAppContext app = new(work.Path, Path.Combine(work.Path, "stage"), "Debug", "AnyCPU", null, default);
        string hash = PreparedSuite.Digest(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => app.InstallRuntimeAsync("net48", new string('0', 64), source: path));
        await app.InstallRuntimeAsync("net48", hash, "first", path);
        File.Delete(path);
        await app.InstallRuntimeAsync("net48", hash, "second");
        Assert.True(File.Exists(Path.Combine(app.Root, "second/Automation/runtime.sha256")));
        Assert.True(File.Exists(Path.Combine(app.Root, "second/Automation/cs/Example.resources.dll")));
    }
}
