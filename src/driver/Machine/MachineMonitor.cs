using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security;
using Unison.Protocol;
using Microsoft.Win32;

namespace Unison.Machine;

/// <summary>
/// Samples how busy the computer it runs on is: processor and network rates are measured between one sample and the
/// next. Reads Windows' counters on Windows and <c>/proc</c> on Linux; elsewhere only disks, network and processes.
/// </summary>
public sealed class MachineMonitor
{
    private static readonly string[] HiddenMounts = ["/boot", "/snap", "/run", "/sys", "/proc", "/dev", "/var/lib/docker"];

    /// <summary>
    /// How long the network adapters listed are used before they are listed again: listing them takes a quarter of a
    /// second on a computer with many virtual adapters, reading the counters of those up a millisecond.
    /// </summary>
    private static readonly TimeSpan AdaptersKept = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private (long Idle, long Total) _cpu;
    private long _networkTicks;
    private NetworkInterface[] _adapters = [];
    private long _adaptersListed;
    private Dictionary<string, (long Received, long Sent)> _bytes = [];

    /// <summary>Starts measuring: the first sample's rates are since now.</summary>
    public MachineMonitor()
    {
        _cpu = CpuTimes();
        NetworkSince();
        _networkTicks = DateTime.UtcNow.Ticks;
    }

    /// <summary>
    /// The computer's operating system as people name it, read from the registry: the version a process is told says
    /// Windows 8 without a compatibility manifest and 10 for Windows 11. "Windows 11 Enterprise 25H2 (build
    /// 26200.9911), 64-bit"; the runtime's description elsewhere.
    /// </summary>
    public static string System()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return RuntimeInformation.OSDescription.Trim();
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key?.GetValue("ProductName") is string product)
            {
                return DescribeWindows(
                    product,
                    key.GetValue("DisplayVersion") as string ?? key.GetValue("ReleaseId") as string,
                    key.GetValue("CurrentBuildNumber") as string ?? key.GetValue("CurrentBuild") as string,
                    key.GetValue("UBR") is int revision ? revision : null,
                    key.GetValue("CSDVersion") as string,
                    Environment.Is64BitOperatingSystem
                );
            }
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException or IOException)
        {
            // The runtime's description, below.
        }
        return RuntimeInformation.OSDescription.Trim();
    }

    /// <summary>
    /// Names a Windows from the registry's values: "Windows 11 Enterprise 25H2 (build 26200.9911), 64-bit" or "Windows 7
    /// Professional SP1 (build 7601), 64-bit". The registry's product name says Windows 10 on Windows 11 too; builds from
    /// 22000 are Windows 11.
    /// </summary>
    /// <param name="productName">ProductName, with the edition.</param>
    /// <param name="release">DisplayVersion, or ReleaseId where there is none; null before Windows 10.</param>
    /// <param name="build">CurrentBuildNumber.</param>
    /// <param name="revision">UBR, the build's update revision; null before Windows 10.</param>
    /// <param name="servicePack">CSDVersion, such as "Service Pack 1".</param>
    /// <param name="is64Bit">Whether the system is 64-bit.</param>
    public static string DescribeWindows(
        string productName,
        string? release,
        string? build,
        int? revision,
        string? servicePack,
        bool is64Bit
    )
    {
        string name = productName.Trim();
        bool numbered = int.TryParse(build, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number);
        if (numbered && number >= 22000 && name.StartsWith("Windows 10", StringComparison.Ordinal))
            name = "Windows 11" + name.Substring("Windows 10".Length);
        string pack = string.IsNullOrWhiteSpace(servicePack) ? "" : " " + servicePack!.Trim().Replace("Service Pack ", "SP");
        string version = string.IsNullOrWhiteSpace(release) ? "" : " " + release!.Trim();
        string detail =
            !numbered ? ""
            : revision is { } update ? $" (build {number}.{update.ToString(CultureInfo.InvariantCulture)})"
            : $" (build {number})";
        return $"{name}{pack}{version}{detail}, {(is64Bit ? "64-bit" : "32-bit")}";
    }

    /// <summary>How busy the computer is now.</summary>
    public MachineSample Sample()
    {
        lock (_gate)
        {
            long now = DateTime.UtcNow.Ticks;
            (long idle, long total) = CpuTimes();
            long spent = total - _cpu.Total;
            double cpu = spent > 0 ? Math.Max(0, Math.Min(100, 100.0 * (spent - (idle - _cpu.Idle)) / spent)) : 0;
            _cpu = (idle, total);

            (long received, long sent) = NetworkSince();
            double seconds = Math.Max(0.001, TimeSpan.FromTicks(now - _networkTicks).TotalSeconds);
            long receivedRate = (long)(received / seconds);
            long sentRate = (long)(sent / seconds);
            _networkTicks = now;

            (long used, long all) = Memory();
            return new MachineSample(now, Math.Round(cpu, 1), used, all, Disks(), receivedRate, sentRate, Processes());
        }
    }

    private static (long Idle, long Total) CpuTimes()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Kernel time includes idle time.
                return GetSystemTimes(out long idle, out long kernel, out long user) ? (idle, kernel + user) : (0, 0);
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                string line = File.ReadLines("/proc/stat").First();
                long[] fields =
                [
                    .. line.Split([' '], StringSplitOptions.RemoveEmptyEntries)
                        .Skip(1)
                        .Take(8)
                        .Select(field => long.Parse(field, CultureInfo.InvariantCulture)),
                ];
                return (fields[3] + fields[4], fields.Sum());
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return (0, 0);
    }

    // Reading the machine identity must not advance the CPU or network sampling interval.
    internal static long TotalMemoryMB => Memory().Total;

    private static (long Used, long Total) Memory()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                MemoryStatus status = new() { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (GlobalMemoryStatusEx(ref status))
                    return ((long)((status.TotalPhys - status.AvailPhys) / 1048576), (long)(status.TotalPhys / 1048576));
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                Dictionary<string, long> info = File.ReadLines("/proc/meminfo")
                    .Select(line => line.Split([':'], 2))
                    .Where(parts => parts.Length == 2)
                    .ToDictionary(
                        parts => parts[0],
                        parts =>
                            long.TryParse(parts[1].Trim().Split(' ')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long kb)
                                ? kb
                                : 0
                    );
                long total = info.TryGetValue("MemTotal", out long t) ? t : 0;
                long available = info.TryGetValue("MemAvailable", out long a) ? a : 0;
                return ((total - available) / 1024, total / 1024);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return (0, 0);
    }

    private static List<DiskUse> Disks()
    {
        List<DiskUse> disks = [];
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.TotalSize < 1L << 30)
                    continue;
                if (HiddenMounts.Any(hidden => drive.Name.StartsWith(hidden, StringComparison.Ordinal)))
                    continue;
                disks.Add(new DiskUse(drive.Name, (drive.TotalSize - drive.TotalFreeSpace) / 1048576, drive.TotalSize / 1048576));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return disks;
    }

    /// <summary>Bytes received and sent since the last call by the adapters up, loopback left out.</summary>
    private (long Received, long Sent) NetworkSince()
    {
        long now = DateTime.UtcNow.Ticks;
        try
        {
            if (now - _adaptersListed > AdaptersKept.Ticks)
            {
                _adapters =
                [
                    .. NetworkInterface
                        .GetAllNetworkInterfaces()
                        .Where(adapter =>
                            adapter.OperationalStatus == OperationalStatus.Up
                            && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback
                        ),
                ];
                _adaptersListed = now;
            }
        }
        catch (NetworkInformationException) { }
        catch (PlatformNotSupportedException) { }
        long received = 0,
            sent = 0;
        Dictionary<string, (long Received, long Sent)> bytes = [];
        foreach (NetworkInterface adapter in _adapters)
        {
            try
            {
                IPInterfaceStatistics statistics = adapter.GetIPStatistics();
                (long Received, long Sent) read = (statistics.BytesReceived, statistics.BytesSent);
                // An adapter new to the list counts from its first reading on.
                if (_bytes.TryGetValue(adapter.Id, out (long Received, long Sent) before))
                {
                    received += Math.Max(0, read.Received - before.Received);
                    sent += Math.Max(0, read.Sent - before.Sent);
                }
                bytes[adapter.Id] = read;
            }
            catch (NetworkInformationException)
            {
                // Gone since it was listed: the adapters are listed again next time.
                _adaptersListed = 0;
            }
            catch (PlatformNotSupportedException) { }
        }
        _bytes = bytes;
        return (received, sent);
    }

    private static int Processes()
    {
        Process[] processes = Process.GetProcesses();
        foreach (Process process in processes)
            process.Dispose();
        return processes.Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
