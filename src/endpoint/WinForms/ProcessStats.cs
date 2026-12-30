using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Unison.Protocol;

namespace Unison.Endpoint;

/// <summary>The app's process and those it started, measured through Windows.</summary>
internal static class ProcessStats
{
    private const uint QueryInformation = 0x0400;
    private const uint VmRead = 0x0010;
    private const uint QueryLimited = 0x1000;
    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;
    private const int Page = 4096;
    private static readonly int CurrentId = Process.GetCurrentProcess().Id;

    /// <summary>This process first, then every process it started and theirs (console hosts left out).</summary>
    public static IReadOnlyList<ProcessInfo> Family(long largeFrom)
    {
        int self = CurrentId;
        Dictionary<int, (int Parent, string Name, int Threads)> all = Snapshot();
        List<int> ids = [self];
        for (int i = 0; i < ids.Count; i++)
        {
            foreach (KeyValuePair<int, (int Parent, string Name, int Threads)> each in all)
                if (each.Value.Parent == ids[i] && each.Key != ids[i] && !ids.Contains(each.Key))
                    ids.Add(each.Key);
        }
        List<ProcessInfo> family = [];
        foreach (int id in ids)
        {
            if (!all.TryGetValue(id, out (int Parent, string Name, int Threads) entry))
                continue;
            if (id != self && string.Equals(entry.Name, "conhost", StringComparison.OrdinalIgnoreCase))
                continue;
            if (Measure(id, entry.Parent, entry.Name, entry.Threads, id == self, largeFrom) is { } measured)
                family.Add(measured);
        }
        return family;
    }

    private static ProcessInfo? Measure(int id, int parent, string name, int threads, bool own, long largeFrom)
    {
        IntPtr process = OpenProcess(QueryInformation | VmRead, false, id);
        if (process == IntPtr.Zero)
            process = OpenProcess(QueryLimited, false, id);
        if (process == IntPtr.Zero)
            return null;
        try
        {
            long workingSet = 0,
                committed = 0;
            long? privateWorkingSet = null;
            MemoryCountersEx2 counters = new() { Size = (uint)Marshal.SizeOf<MemoryCountersEx2>() };
            if (GetProcessMemoryInfo(process, ref counters, counters.Size))
            {
                workingSet = (long)counters.WorkingSetSize;
                committed = (long)counters.PrivateUsage;
                privateWorkingSet = (long)counters.PrivateWorkingSetSize;
            }
            else
            {
                // Before Windows 10 1809 the counters stop before the private working set.
                counters.Size = (uint)Marshal.OffsetOf<MemoryCountersEx2>(nameof(MemoryCountersEx2.PrivateWorkingSetSize));
                if (GetProcessMemoryInfo(process, ref counters, counters.Size))
                {
                    workingSet = (long)counters.WorkingSetSize;
                    committed = (long)counters.PrivateUsage;
                }
            }
            GetProcessHandleCount(process, out uint handles);
            double cpu = GetProcessTimes(process, out _, out _, out long kernel, out long user) ? (kernel + user) / 1e7 : 0;
            long? managed = own ? GC.GetTotalMemory(false) : null;
            long? managedCommitted = null;
#if NET
            if (own)
                managedCommitted = GC.GetGCMemoryInfo().TotalCommittedBytes;
#endif
            return new ProcessInfo(
                id,
                parent,
                name,
                workingSet,
                privateWorkingSet,
                committed,
                threads,
                (int)handles,
                (int)GetGuiResources(process, 0),
                (int)GetGuiResources(process, 1),
                Math.Round(cpu, 2),
                managed,
                managedCommitted,
                largeFrom > 0 ? Large(process, largeFrom) : []
            );
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>The committed private allocations of at least <paramref name="from"/> bytes, with their pages in RAM.</summary>
    private static List<Allocation> Large(IntPtr process, long from)
    {
        Dictionary<long, List<(long Address, long Size)>> byAllocation = [];
        long address = 0;
        int size = Marshal.SizeOf<MemoryBasicInformation>();
        while (VirtualQueryEx(process, new IntPtr(address), out MemoryBasicInformation info, new IntPtr(size)) != IntPtr.Zero)
        {
            long region = info.RegionSize.ToInt64();
            if (info.State == MemCommit && info.Type == MemPrivate)
            {
                long allocation = info.AllocationBase.ToInt64();
                if (!byAllocation.TryGetValue(allocation, out List<(long, long)>? regions))
                    byAllocation[allocation] = regions = [];
                regions.Add((info.BaseAddress.ToInt64(), region));
            }
            long next = info.BaseAddress.ToInt64() + region;
            if (next <= address)
                break;
            address = next;
        }
        List<Allocation> large = [];
        foreach (List<(long Address, long Size)> regions in byAllocation.Values)
        {
            long total = regions.Sum(each => each.Size);
            if (total < from)
                continue;
            long resident = 0;
            foreach ((long start, long length) in regions)
            {
                int pages = (int)(length / Page);
                // PSAPI_WORKING_SET_EX_INFORMATION: the address, then its attributes (bit 0: in RAM).
                long[] query = new long[pages * 2];
                for (int i = 0; i < pages; i++)
                    query[i * 2] = start + (long)i * Page;
                if (QueryWorkingSetEx(process, query, query.Length * 8))
                    for (int i = 0; i < pages; i++)
                        if ((query[i * 2 + 1] & 1) != 0)
                            resident += Page;
            }
            large.Add(new Allocation(total, resident));
        }
        return [.. large.OrderByDescending(each => each.Committed)];
    }

    private static Dictionary<int, (int Parent, string Name, int Threads)> Snapshot()
    {
        Dictionary<int, (int, string, int)> all = [];
        IntPtr snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1))
            throw new Win32Exception();
        try
        {
            ProcessEntry entry = new() { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            {
                string name = entry.ExeFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? entry.ExeFile.Substring(0, entry.ExeFile.Length - 4)
                    : entry.ExeFile;
                all[(int)entry.ProcessId] = ((int)entry.ParentProcessId, name, (int)entry.Threads);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return all;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCountersEx2
    {
        public uint Size;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
        public UIntPtr PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int id);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref MemoryCountersEx2 counters, uint size);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessHandleCount(IntPtr process, out uint count);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address, out MemoryBasicInformation info, IntPtr length);

    [DllImport("psapi.dll")]
    private static extern bool QueryWorkingSetEx(IntPtr process, [In, Out] long[] info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint process);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
}
