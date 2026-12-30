using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Unison.Client;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.Views;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A disk as the monitor shows it: how full it is.</summary>
/// <param name="Name">Where it is mounted.</param>
/// <param name="Percent">How full, 0 to 100.</param>
/// <param name="Text">Used and total space in words.</param>
public sealed record DiskRow(string Name, double Percent, string Text)
{
    /// <summary>Whether it is nearly full.</summary>
    public bool Full => Percent >= 90;
}

/// <summary>
/// How busy a computer has been lately, live: the server's own computer, or one whose host is up. Each refresh asks the
/// server only for the samples taken since the last one it has.
/// </summary>
/// <param name="computer">The computer; null for the server's own.</param>
public sealed partial class MonitorViewModel(string? computer) : ObservableObject
{
    /// <summary>How much time the charts span.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly List<MachineSample> _samples = [];

    /// <summary>The computer; null for the server's own.</summary>
    public string? Computer { get; } = computer;

    /// <summary>The processor's use, 0 to 100 %.</summary>
    [ObservableProperty]
    public partial ChartData Cpu { get; private set; } = ChartData.Empty;

    /// <summary>Memory in use, 0 to 100 %.</summary>
    [ObservableProperty]
    public partial ChartData Memory { get; private set; } = ChartData.Empty;

    /// <summary>Bytes received and sent per second.</summary>
    [ObservableProperty]
    public partial ChartData Network { get; private set; } = ChartData.Empty;

    /// <summary>The processor's use now.</summary>
    [ObservableProperty]
    public partial string CpuNow { get; private set; } = "–";

    /// <summary>Memory in use now.</summary>
    [ObservableProperty]
    public partial string MemoryNow { get; private set; } = "–";

    /// <summary>Memory in use of all, in words.</summary>
    [ObservableProperty]
    public partial string MemoryOf { get; private set; } = "";

    /// <summary>Received per second now.</summary>
    [ObservableProperty]
    public partial string ReceivedNow { get; private set; } = "–";

    /// <summary>Sent per second now.</summary>
    [ObservableProperty]
    public partial string SentNow { get; private set; } = "–";

    /// <summary>How many processes run, and the processor's average over the charts' span.</summary>
    [ObservableProperty]
    public partial string CpuAbout { get; private set; } = "";

    /// <summary>Whether samples have come.</summary>
    [ObservableProperty]
    public partial bool HasSamples { get; private set; }

    /// <summary>Its disks, how full.</summary>
    public ObservableCollection<DiskRow> Disks { get; } = [];

    /// <summary>Asks for the samples taken since the last one it has.</summary>
    /// <param name="client">Authenticated client for the selected server.</param>
    /// <returns>A task that completes after updating the monitor samples.</returns>
    public async Task RefreshAsync(ServerClient client)
    {
        long after = _samples.Count > 0 ? _samples[^1].UtcTicks : 0;
        int most = (int)(Window.TotalSeconds / 2) + 1;
        IReadOnlyList<MachineSample> fresh = await client.Server.SamplesAsync(Computer, after, most);
        if (fresh.Count == 0)
            return;
        _samples.AddRange(fresh);
        long oldest = _samples[^1].UtcTicks - Window.Ticks;
        _samples.RemoveAll(sample => sample.UtcTicks < oldest);
        Show();
    }

    private void Show()
    {
        MachineSample now = _samples[^1];
        List<DateTime> times = [.. _samples.Select(sample => new DateTime(sample.UtcTicks, DateTimeKind.Utc))];
        Cpu = new ChartData(times, [.. _samples.Select(sample => sample.Cpu)], null, 100, Window, Percent, "Processor");
        Memory = new ChartData(times, [.. _samples.Select(MemoryPercent)], null, 100, Window, Percent, "Memory");
        Network = new ChartData(
            times,
            [.. _samples.Select(sample => (double)sample.ReceivedPerSecond)],
            [.. _samples.Select(sample => (double)sample.SentPerSecond)],
            0,
            Window,
            value => Rate((long)value),
            "In",
            "Out"
        );
        CpuNow = Percent(now.Cpu);
        CpuAbout = UiText.Spanish
            ? $"Media: {_samples.Average(sample => sample.Cpu):0} % · Procesos: {now.Processes}"
            : $"{_samples.Average(sample => sample.Cpu):0}% on average · {now.Processes} processes";
        MemoryNow = Percent(MemoryPercent(now));
        MemoryOf = (UiText.Spanish ? $"{Size(now.MemoryUsedMB)} de {Size(now.MemoryTotalMB)}" : $"{Size(now.MemoryUsedMB)} of {Size(now.MemoryTotalMB)}");
        ReceivedNow = Rate(now.ReceivedPerSecond);
        SentNow = Rate(now.SentPerSecond);
        Disks.Set(
            now.Disks.Select(disk => new DiskRow(
                disk.Name,
                disk.TotalMB > 0 ? 100.0 * disk.UsedMB / disk.TotalMB : 0,
                (UiText.Spanish ? $"{Size(disk.TotalMB - disk.UsedMB)} libres de {Size(disk.TotalMB)}" : $"{Size(disk.TotalMB - disk.UsedMB)} left of {Size(disk.TotalMB)}")
            ))
        );
        HasSamples = true;
    }

    private static double MemoryPercent(MachineSample sample) =>
        sample.MemoryTotalMB > 0 ? 100.0 * sample.MemoryUsedMB / sample.MemoryTotalMB : 0;

    private static string Percent(double value) => $"{value.ToString("0", CultureInfo.CurrentCulture)}%";

    /// <summary>Megabytes in words: "512 MB", "15.8 GB", "1.9 TB".</summary>
    /// <param name="megabytes">Memory or disk size in megabytes.</param>
    /// <returns>The size formatted with an appropriate unit.</returns>
    public static string Size(long megabytes) =>
        megabytes >= 1024 * 1024 ? $"{megabytes / 1048576.0:0.0} TB"
        : megabytes >= 1024 ? $"{megabytes / 1024.0:0.0} GB"
        : $"{megabytes} MB";

    /// <summary>Bytes per second in words: "820 B/s", "1.2 MB/s".</summary>
    /// <param name="bytes">Transferred bytes per second.</param>
    /// <returns>The transfer rate formatted per second.</returns>
    public static string Rate(long bytes) =>
        bytes >= 1 << 30 ? $"{bytes / 1073741824.0:0.0} GB/s"
        : bytes >= 1 << 20 ? $"{bytes / 1048576.0:0.0} MB/s"
        : bytes >= 1 << 10 ? $"{bytes / 1024.0:0} KB/s"
        : $"{bytes} B/s";
}
