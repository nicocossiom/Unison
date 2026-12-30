using System;
using Unison.Driver;
using Unison.Machine;
using Xunit;

namespace Unison.Tests;

/// <summary>How a Windows is named from the registry's values.</summary>
[Trait("Speed", "Fast")]
public sealed class WindowsNameTests
{
    [Fact]
    public void Windows_versions_are_described_from_registry_values()
    {
        Assert.Equal(
            "Windows 11 Enterprise 25H2 (build 26200.9911), 64-bit",
            MachineMonitor.DescribeWindows("Windows 10 Enterprise", "25H2", "26200", 9911, null, true)
        );
        Assert.Equal(
            "Windows 10 Pro 22H2 (build 19045.5011), 64-bit",
            MachineMonitor.DescribeWindows("Windows 10 Pro", "22H2", "19045", 5011, null, true)
        );
        Assert.Equal(
            "Windows 10 Pro 1809 (build 17763.1), 32-bit",
            MachineMonitor.DescribeWindows("Windows 10 Pro", "1809", "17763", 1, null, false)
        );
        Assert.Equal(
            "Windows 7 Professional SP1 (build 7601), 64-bit",
            MachineMonitor.DescribeWindows("Windows 7 Professional", null, "7601", null, "Service Pack 1", true)
        );
        Assert.Equal(
            "Windows Server 2022 Standard 21H2 (build 20348.2700), 64-bit",
            MachineMonitor.DescribeWindows("Windows Server 2022 Standard", "21H2", "20348", 2700, "", true)
        );
    }

    [Fact]
    public void The_system_names_a_windows_with_its_build()
    {
        string name = MachineMonitor.System();
        Assert.StartsWith("Windows", name, StringComparison.Ordinal);
        Assert.Contains("(build ", name, StringComparison.Ordinal);
        Assert.DoesNotContain("Windows 8", name, StringComparison.Ordinal);
    }
}
