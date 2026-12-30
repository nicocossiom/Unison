using Unison.Studio.ViewModels;
using Xunit;

namespace Unison.Tests;

[Trait("Speed", "Fast")]
public sealed class RecordingCheckTests
{
    [Fact]
    public void Text_check_preserves_special_characters_as_literals()
    {
        var check = RecordingCheck.Create("label", "Hello \"Ada\"\nC:\\test");
        Assert.Equal("""await app.Ui.Expect("label").ToSayAsync("Hello \u0022Ada\u0022\nC:\\test");""", check.Code);
    }
}
