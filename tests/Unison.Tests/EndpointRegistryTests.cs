using System;
using System.Diagnostics;
using System.IO;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

/// <summary>The file entries that tell a driver and a host which endpoints run on the computer.</summary>
[Trait("Speed", "Fast")]
public sealed class EndpointRegistryTests
{
    private const int Port = 1;

    private static RunningApp Entry(int processId, DateTimeOffset? start = null) =>
        new("RegistryTest", processId, Port, "RegistryTest.exe", false, null, null, start);

    [Fact]
    public void Writes_the_start_of_the_process_and_leaves_no_partial_file()
    {
        string path = EndpointRegistry.Register(Entry(Environment.ProcessId));
        try
        {
            RunningApp written = Assert.Single(
                EndpointRegistry.Running(),
                each => each.ProcessId == Environment.ProcessId && each.Port == Port
            );
            Assert.NotNull(written.ProcessStart);
            Assert.True(
                (ProcessState.StartOf(Environment.ProcessId)!.Value - written.ProcessStart.Value).Duration() < TimeSpan.FromSeconds(2)
            );
            Assert.DoesNotContain(
                Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"),
                file => file.StartsWith(path, StringComparison.Ordinal)
            );
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Drops_entries_of_reused_or_ended_processes_and_keeps_unreadable_ones()
    {
        // Reused process id with an old start time is dropped.
        string reusedPath = EndpointRegistry.Register(Entry(Environment.ProcessId, DateTimeOffset.UtcNow.AddDays(-30)));
        try
        {
            Assert.DoesNotContain(EndpointRegistry.Running(), each => each.ProcessId == Environment.ProcessId && each.Port == Port);
            Assert.False(File.Exists(reusedPath));
        }
        finally
        {
            if (File.Exists(reusedPath))
                File.Delete(reusedPath);
        }

        // Ended process entry is dropped.
        using Process ended = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit") { CreateNoWindow = true, UseShellExecute = false })!;
        ended.WaitForExit();
        string endedPath = EndpointRegistry.Register(Entry(ended.Id, DateTimeOffset.UtcNow));
        try
        {
            Assert.DoesNotContain(EndpointRegistry.Running(), each => each.ProcessId == ended.Id && each.Port == Port);
            Assert.False(File.Exists(endedPath));
        }
        finally
        {
            if (File.Exists(endedPath))
                File.Delete(endedPath);
        }

        // The System process (id 4) cannot be opened without elevated rights, so it is kept.
        Assert.True(ProcessState.IsRunning(4));
        string systemPath = EndpointRegistry.Register(Entry(4));
        try
        {
            Assert.Contains(EndpointRegistry.Running(), each => each.ProcessId == 4 && each.Port == Port);
        }
        finally
        {
            if (File.Exists(systemPath))
                File.Delete(systemPath);
        }
    }

    [Fact]
    public void Reads_the_parent_from_a_stat_line_and_knows_the_current_parent()
    {
        (string Stat, int? Parent)[] cases =
        [
            ("1234 (bash) S 99 1234 1234", 99),
            ("1234 (a b) c) S 77 1234", 77),
            ("", null),
            ("1234 bash S 99", null),
            ("1234 (bash)", null),
            ("1234 (bash) S", null),
            ("1234 (bash) S x 1", null),
        ];
        foreach ((string stat, int? parent) in cases)
            Assert.Equal(parent, EndpointRegistry.ParentFromStat(stat));

        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            Assert.True(EndpointRegistry.ParentProcessId() > 0);
    }
}
