using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Unison.Client;
using Xunit;

namespace Unison.Tests;

/// <summary>The checks made before a test project is built into a suite.</summary>
public sealed class TestProjectsTests
{
    private static string Root => new DirectoryInfo(AppContext.BaseDirectory).Parent!.Parent!.Parent!.Parent!.Parent!.FullName;

    private static string Sample(string folder, string project) => Path.Combine(Root, "samples", folder, project);

    [Fact]
    [Trait("Speed", "Fast")]
    public async Task Toolchain_checks_report_missing_or_old_sdks()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"unison-no-dotnet-{Guid.NewGuid():N}", "dotnet.exe");
        IReadOnlyList<TestProjectCheck> checks = await new TestProjects(missing).CheckAsync(
            Sample("SampleUiTests", "SampleUiTests.csproj")
        );
        TestProjectCheck toolchain = Assert.Single(checks);
        Assert.False(toolchain.Passed);
        Assert.Equal("Toolchain", toolchain.Subject);
        Assert.Contains("The .NET SDK is not installed", toolchain.Message, StringComparison.Ordinal);

        Assert.Contains(
            "Install the .NET 10 SDK",
            TestProjects.SdkProblem("9.0.321", ["net9.0", "net10.0-windows"]),
            StringComparison.Ordinal
        );
        Assert.Null(TestProjects.SdkProblem("10.0.100", ["net48", "netstandard2.0", "net9.0-windows", "net10.0"]));
    }

    [Fact]
    public async Task Checks_declared_projects_non_test_apps_and_missing_app_items()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"unison-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            string project = Path.Combine(folder, "Missing.UiTests.csproj");
            await File.WriteAllTextAsync(
                project,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <UnisonApp Include="../Nowhere/Nowhere.csproj" Name="nowhere" />
                    <PackageReference Include="Unison.Testing" Version="0.*" />
                  </ItemGroup>
                </Project>
                """
            );

            Task<IReadOnlyList<TestProjectCheck>> declaredTask = new TestProjects().CheckAsync(
                Sample("SampleUiTests", "SampleUiTests.csproj")
            );
            Task<IReadOnlyList<TestProjectCheck>> appTask = new TestProjects().CheckAsync(
                Sample("AutomationSample", "AutomationSample.csproj")
            );
            Task<IReadOnlyList<TestProjectCheck>> missingTask = new TestProjects().CheckAsync(project);

            IReadOnlyList<TestProjectCheck> declared = await declaredTask;
            Assert.All(declared, check => Assert.True(check.Passed, check.Message));
            Assert.Equal("Declared Unison tests.", declared.Single(check => check.Subject == "Test project").Message);
            Assert.Contains(declared, check => check.Subject == "App sample");

            IReadOnlyList<TestProjectCheck> appChecks = await appTask;
            TestProjectCheck appProject = appChecks.Single(check => check.Subject == "Test project");
            Assert.False(appProject.Passed);
            Assert.Contains("does not reference Unison.Testing,", appProject.Message, StringComparison.Ordinal);
            Assert.Contains("OutputType WinExe", appProject.Message, StringComparison.Ordinal);

            IReadOnlyList<TestProjectCheck> missingChecks = await missingTask;
            TestProjectCheck missingApp = missingChecks.Single(check => check.Subject == "App nowhere");
            Assert.False(missingApp.Passed);
            Assert.Contains("does not exist", missingApp.Message, StringComparison.Ordinal);
            Assert.True(missingChecks.Single(check => check.Subject == "Test project").Passed);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task An_xunit_project_is_refused_with_what_to_write_instead()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"unison-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            string project = Path.Combine(folder, "Library.Tests.csproj");
            await File.WriteAllTextAsync(
                project,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsTestProject>true</IsTestProject>
                  </PropertyGroup>
                </Project>
                """
            );

            IReadOnlyList<TestProjectCheck> checks = await new TestProjects().CheckAsync(project);
            TestProjectCheck check = checks.Single(each => each.Subject == "Test project");
            Assert.False(check.Passed);
            Assert.Contains(TestProjects.TestFrameworkNotSupported, check.Message, StringComparison.Ordinal);

            InvalidOperationException listing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new TestProjects().ListTestsAsync(project)
            );
            Assert.Equal(TestProjects.TestFrameworkNotSupported, listing.Message);
            InvalidOperationException building = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new TestProjects().BuildAsync(project, "win-x64")
            );
            Assert.Equal(TestProjects.TestFrameworkNotSupported, building.Message);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
