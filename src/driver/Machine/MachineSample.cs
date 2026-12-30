using System.Collections.Generic;

namespace Unison.Machine;

/// <summary>How busy a computer is at a moment: processor, memory, disks and network.</summary>
/// <param name="UtcTicks">When, in UTC ticks.</param>
/// <param name="Cpu">The share of the processors in use since the sample before, 0 to 100.</param>
/// <param name="MemoryUsedMB">Memory in use.</param>
/// <param name="MemoryTotalMB">All its memory.</param>
/// <param name="Disks">Its fixed disks, by where they are mounted.</param>
/// <param name="ReceivedPerSecond">Bytes received per second on its network adapters since the sample before.</param>
/// <param name="SentPerSecond">Bytes sent per second on its network adapters since the sample before.</param>
/// <param name="Processes">How many processes run.</param>
public sealed record MachineSample(
    long UtcTicks,
    double Cpu,
    long MemoryUsedMB,
    long MemoryTotalMB,
    IReadOnlyList<DiskUse> Disks,
    long ReceivedPerSecond,
    long SentPerSecond,
    int Processes
);

/// <summary>A disk's space.</summary>
/// <param name="Name">Where it is mounted: <c>C:\</c>, <c>/</c>.</param>
/// <param name="UsedMB">Space in use.</param>
/// <param name="TotalMB">All its space.</param>
public sealed record DiskUse(string Name, long UsedMB, long TotalMB);
