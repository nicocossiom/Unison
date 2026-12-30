using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Unison.Server;
using Unison.Studio.ViewModels;
using Xunit;

namespace Unison.Tests;

/// <summary>How the Studio checks and completes a server's configuration against the schema the server gives.</summary>
[Trait("Speed", "Fast")]
public sealed class ConfigEditingTests
{
    private static readonly SchemaNode Schema = SchemaNode.Parse(ConfigSchema.Json);

    private const string Config = """
        {
          "port": 47960,
          "vms": [
            {
              "name": "win11",
              "template": "C:\\vm"
            }
          ]
        }
        """;

    [Fact]
    public void Checks_valid_invalid_syntax_error_and_local_only_configurations()
    {
        Assert.Empty(JsonText.Check(Config, Schema, local: false, out JsonObject? value));
        Assert.Equal(47960, (int)value!["port"]!);

        string text = Config.Replace("\"port\": 47960", "\"prot\": 47960").Replace("\"name\": \"win11\"", "\"cpus\": \"two\"");
        IReadOnlyList<JsonProblem> problems = JsonText.Check(text, Schema, local: false, out _);
        Assert.Contains(problems, problem => problem.Line == 2 && problem.Message.Contains("\"port\"?"));
        Assert.Contains(problems, problem => problem.Line == 5 && problem.Message.Contains("whole number"));
        Assert.Contains(problems, problem => problem.Message.Contains("needs \"name\""));
        Assert.Contains(problems, problem => problem.Message.Contains("needs \"port\""));

        IReadOnlyList<JsonProblem> syntaxProblems = JsonText.Check(
            Config.Replace("47960,", "47960"),
            Schema,
            local: false,
            out JsonObject? badValue
        );
        Assert.Null(badValue);
        Assert.Equal(3, Assert.Single(syntaxProblems).Line);

        IReadOnlyList<JsonProblem> localProblems = JsonText.Check(
            """{ "port": 0, "local": true, "guests": true }""",
            Schema,
            local: true,
            out _
        );
        Assert.Contains(localProblems, problem => problem.Message.Contains("shared server only"));
    }

    [Fact]
    public void Completes_missing_options_nested_pool_options_and_describes_keys()
    {
        string text = Config.Insert(1, "\n  ");
        string[] offered = [.. JsonText.Complete(text, 4, Schema, local: false).Select(choice => choice.Label)];
        Assert.Contains("name", offered);
        Assert.Contains("guests", offered);
        Assert.DoesNotContain("port", offered);
        Assert.DoesNotContain("vms", offered);
        Assert.DoesNotContain("local", offered);
        Assert.DoesNotContain("guests", JsonText.Complete(text, 4, Schema, local: true).Select(choice => choice.Label));

        int inPool = Config.IndexOf("\"template\"");
        string poolText = Config.Insert(inPool, "\"pro\n      ");
        JsonCompletion choice = Assert.Single(
            JsonText.Complete(poolText, inPool + 4, Schema, local: false),
            each => each.Label == "provider"
        );
        Assert.Equal("\"provider\": \"qemu\"", choice.Insert);

        string valueText = Config.Insert(inPool, "\"runsOnly\": ");
        Assert.Equal(["true", "false", "null"], JsonText.Complete(valueText, inPool + 12, Schema, local: false).Select(each => each.Label));

        string? description = JsonText.Describe(Config, Config.IndexOf("\"port\"") + 2, Schema);
        Assert.StartsWith("Port · after a restart", description);
    }
}
