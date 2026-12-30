using System;
using System.IO;
using Unison.Driver;
using Xunit;

namespace Unison.Tests;

/// <summary>unisontest.json and unisontest.user.json: the variables they set, and what wins over them.</summary>
[Trait("Speed", "Fast")]
[Collection(nameof(TestSettingsTests))]
public sealed class TestSettingsTests : IDisposable
{
    private static readonly string[] Variables =
    [
        SessionOptions.SpeedVariable,
        SessionOptions.AppWindowsVariable,
        "UNISON_RETRIES",
        "UNISON_SCREENSHOTS",
        UnisonTestSettings.ProfileVariable,
    ];

    private readonly string _folder = Directory.CreateTempSubdirectory("unisontest-").FullName;

    public TestSettingsTests()
    {
        foreach (string variable in Variables)
            Environment.SetEnvironmentVariable(variable, null);
    }

    public void Dispose()
    {
        foreach (string variable in Variables)
            Environment.SetEnvironmentVariable(variable, null);
        Directory.Delete(_folder, true);
    }

    private void Write(string file, string json) => File.WriteAllText(Path.Combine(_folder, file), json);

    [Fact]
    public void Options_set_their_variables_and_comments_are_allowed()
    {
        Write(UnisonTestSettings.File, "// shared\n{ \"speed\": \"slow\", \"retries\": 2, \"screenshots\": false, }");
        Assert.Null(UnisonTestSettings.Apply([], _folder));
        Assert.Equal("slow", Environment.GetEnvironmentVariable(SessionOptions.SpeedVariable));
        Assert.Equal("2", Environment.GetEnvironmentVariable("UNISON_RETRIES"));
        Assert.Equal("0", Environment.GetEnvironmentVariable("UNISON_SCREENSHOTS"));
    }

    [Fact]
    public void The_environment_wins_over_the_file()
    {
        Write(UnisonTestSettings.File, "{ \"speed\": \"slow\" }");
        Environment.SetEnvironmentVariable(SessionOptions.SpeedVariable, "full");
        Assert.Null(UnisonTestSettings.Apply([], _folder));
        Assert.Equal("full", Environment.GetEnvironmentVariable(SessionOptions.SpeedVariable));
    }

    [Fact]
    public void The_user_file_and_a_chosen_profile_go_over_the_shared_file()
    {
        Write(
            UnisonTestSettings.File,
            "{ \"speed\": \"slow\", \"profiles\": { \"Watchable\": { \"speed\": \"watchable\", \"apps\": \"front\" } } }"
        );
        Write(UnisonTestSettings.UserFile, "{ \"retries\": 1, \"profile\": \"Watchable\" }");
        Assert.Null(UnisonTestSettings.Apply([], _folder));
        Assert.Equal("watchable", Environment.GetEnvironmentVariable(SessionOptions.SpeedVariable));
        Assert.Equal("front", Environment.GetEnvironmentVariable(SessionOptions.AppWindowsVariable));
        Assert.Equal("1", Environment.GetEnvironmentVariable("UNISON_RETRIES"));
    }

    [Fact]
    public void The_profile_option_wins_over_the_files_profile()
    {
        Write(
            UnisonTestSettings.File,
            "{ \"profile\": \"A\", \"profiles\": { \"A\": { \"speed\": \"slow\" }, \"B\": { \"speed\": \"watchable\" } } }"
        );
        Assert.Null(UnisonTestSettings.Apply(["--profile", "B"], _folder));
        Assert.Equal("watchable", Environment.GetEnvironmentVariable(SessionOptions.SpeedVariable));
    }

    [Theory]
    [InlineData("{ \"sped\": \"slow\" }", "not an option")]
    [InlineData("{ \"speed\": \"fast\" }", "one of full, watchable, slow")]
    [InlineData("{ \"retries\": \"2\" }", "whole number")]
    [InlineData("{ \"profile\": \"Missing\" }", "no profile Missing")]
    [InlineData("{ \"speed\": ", "not valid JSON")]
    public void A_wrong_file_is_refused_saying_why(string json, string why)
    {
        Write(UnisonTestSettings.File, json);
        Assert.Contains(why, UnisonTestSettings.Apply([], _folder));
    }
}

/// <summary>Runs <see cref="TestSettingsTests"/> alone: they change the process's environment, which other tests read.</summary>
[CollectionDefinition(nameof(TestSettingsTests), DisableParallelization = true)]
public sealed class TestSettingsCollection;
