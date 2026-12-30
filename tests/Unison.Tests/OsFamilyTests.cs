using Unison.Client;
using Xunit;

namespace Unison.Tests;

/// <summary>How a pool's system is named in the Studio.</summary>
[Trait("Speed", "Fast")]
public sealed class OsFamilyTests
{
    [Fact]
    public void Systems_are_named_by_their_family()
    {
        (string Os, string Family)[] cases =
        [
            ("Windows 11 Pro (core)", "Windows 11"),
            ("Microsoft Windows 10 Enterprise LTSC", "Windows 10"),
            ("Windows 7 Professional", "Windows 7"),
            ("Windows Server 2022 Datacenter", "Windows Server 2022"),
            ("Windows  8.1", "Windows 8.1"),
            ("Ubuntu 24.04", "Ubuntu 24.04"),
        ];
        foreach ((string os, string family) in cases)
            Assert.Equal(family, OsFamily.Of(os));
    }
}
