using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Unison.Tests;

/// <summary>What the command line and the assistant tools offer for choosing and repeating tests.</summary>
public sealed class CliTestOptionsTests
{
    private static string Cli
    {
        get
        {
            // tests/Unison.Tests/bin/<configuration>/<framework>/
            DirectoryInfo output = new(AppContext.BaseDirectory);
            string configuration = output.Parent!.Name;
            DirectoryInfo root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
            return Path.Combine(root.FullName, "src", "apps", "Cli", "bin", configuration, "net10.0", "unison.exe");
        }
    }

    private static async Task<(string Output, string Error)> RunAsync(string arguments, string input)
    {
        using Process cli = Process.Start(
            new ProcessStartInfo(Cli, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        )!;
        await cli.StandardInput.WriteLineAsync(input);
        cli.StandardInput.Close();
        Task<string> output = cli.StandardOutput.ReadToEndAsync();
        Task<string> error = cli.StandardError.ReadToEndAsync();
        try
        {
            await cli.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            cli.Kill(true);
            Assert.Fail("unison did not end.");
        }
        return (await output, await error);
    }

    [Fact]
    public async Task The_usage_text_lists_the_options_for_choosing_and_repeating_tests()
    {
        (_, string error) = await RunAsync("", "");

        foreach (string option in new[] { "--exclude-tag", "--scenario", "--retries", "--test-timeout", "--fail-fast", "--rerun-failed" })
            Assert.Contains(option, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_run_tests_tool_takes_the_filter_and_retry_inputs_and_list_tests_says_what_it_knows()
    {
        (string output, _) = await RunAsync("mcp", """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");

        using JsonDocument answer = JsonDocument.Parse(output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]);
        JsonElement tools = answer.RootElement.GetProperty("result").GetProperty("tools");
        JsonElement run = tools.EnumerateArray().First(tool => tool.GetProperty("name").GetString() == "run_tests");
        JsonElement inputs = run.GetProperty("inputSchema").GetProperty("properties");
        foreach (string input in new[] { "exclude_tags", "scenarios", "retries", "test_timeout_seconds", "fail_fast", "rerun_failed" })
            Assert.True(inputs.TryGetProperty(input, out _), input);
        Assert.Contains("patterns", run.GetProperty("description").GetString(), StringComparison.Ordinal);
    }
}
