using Unison.Client;
using Xunit;

namespace Unison.Tests;

/// <summary>Which framework an app built for several is launched in, when its UnisonApp item names none.</summary>
[Trait("Speed", "Fast")]
public sealed class AppFrameworkTests
{
    [Theory]
    [InlineData("net48;net10.0-windows", "net10.0-windows")]
    [InlineData("net10.0-windows;net48", "net10.0-windows")]
    [InlineData("net8.0-windows;net10.0-windows", "net10.0-windows")]
    [InlineData("net472;net48", "net48")]
    [InlineData("netcoreapp3.1;net48", "netcoreapp3.1")]
    [InlineData("net48", "net48")]
    public void The_newest_is_chosen(string frameworks, string chosen) => Assert.Equal(chosen, TestProjects.Newest(frameworks.Split(';')));
}
