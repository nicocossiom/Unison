using Unison.Studio.ViewModels;
using Xunit;

namespace Unison.Tests;

[Trait("Speed", "Fast")]
public sealed class FailureTextTests
{
    [Fact]
    public void Text_expectation_shows_both_values_even_when_actual_is_empty()
    {
        string summary = FailureText.Summary("Timed out after 0.5 s waiting for \"title\" to say \"Ready\"; it says \"\".");
        Assert.Equal("title · Timed out after 0.5 s\nExpected   \"Ready\"\nActual     \"\"", summary);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("Unable to launch\r\n   at Setup()", "Unable to launch")]
    [InlineData("Connection closed", "Connection closed")]
    [InlineData("Expected \"x\" but saw \"y\"", "Expected \"x\" but saw \"y\"")]
    public void Other_failures_keep_the_first_line(string? error, string expected) =>
        Assert.Equal(expected, FailureText.Summary(error));
}
