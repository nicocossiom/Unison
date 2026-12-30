using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Unison.Tests;

/// <summary>A suite of declared tests run as test explorers and dotnet test run it: on Microsoft.Testing.Platform.</summary>
public sealed class TestPlatformTests
{
    private static string Suite()
    {
        DirectoryInfo output = new(AppContext.BaseDirectory);
        string root = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(root, "samples", "SampleUiTests", "bin", output.Parent!.Name, "net10.0", "SampleUiTests.exe");
    }

    private static async Task<(int Exit, string Output)> RunAsync(params string[] args)
    {
        ProcessStartInfo start = new(Suite())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["NO_COLOR"] = "1";
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        return (process.ExitCode, await output + await error);
    }

    [Fact]
    public async Task Lists_runs_by_uid_and_reports_on_the_platform_and_runs_as_before_without_its_options()
    {
        (int listed, string list) = await RunAsync("--list-tests");
        Assert.Equal(0, listed);
        Assert.Contains("Starts ungreeted", list, StringComparison.Ordinal);
        Assert.Contains("found 4 test(s)", list, StringComparison.Ordinal);

        (int wrong, string refused) = await RunAsync("--list-tests", "--param", "nameless");
        Assert.NotEqual(0, wrong);
        Assert.Contains("--param takes name=value: nameless", refused, StringComparison.Ordinal);

        (int own, string manifest) = await RunAsync("--list");
        Assert.Equal(0, own);
        Assert.StartsWith("{\"kind\":\"declared\"", manifest.Trim(), StringComparison.Ordinal);

        string results = Path.Combine(Path.GetTempPath(), $"unison-platform-{Guid.NewGuid():N}");
        try
        {
            (int ran, string run) = await RunAsync(
                "--filter-uid",
                "SampleTests.StartsUngreetedAsync",
                "--report-trx",
                "--results-directory",
                results
            );
            Assert.True(ran == 0, run);
            Assert.Contains("succeeded: 1", run, StringComparison.Ordinal);
            string trx = File.ReadAllText(Assert.Single(Directory.GetFiles(results, "*.trx")));
            Assert.Contains("testName=\"Starts ungreeted\"", trx, StringComparison.Ordinal);
            Assert.Contains("outcome=\"Passed\"", trx, StringComparison.Ordinal);
            Assert.NotEmpty(Directory.GetFiles(results, "report.html", SearchOption.AllDirectories));
            Assert.Contains(
                Directory.GetFiles(results, "*.png", SearchOption.AllDirectories),
                file => file.Contains("starts-ungreeted", StringComparison.Ordinal)
            );
        }
        finally
        {
            if (Directory.Exists(results))
                Directory.Delete(results, true);
        }
    }
}
