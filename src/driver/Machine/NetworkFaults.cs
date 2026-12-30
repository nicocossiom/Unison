using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Unison.Protocol;

namespace Unison.Machine;

/// <summary>
/// Faults on this computer's network traffic, through WinDivert: each fault takes the packets its filter matches out of
/// Windows' network stack and puts back those that survive it, late when it delays them. Healing a fault, or ending
/// this process, gives the traffic back to Windows untouched. Needs administrator rights.
/// </summary>
public sealed class NetworkFaults : IDisposable
{
    private readonly Dictionary<string, Diversion> _active = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The faults on the traffic now.</summary>
    public IReadOnlyList<NetworkFault> Active
    {
        get
        {
            lock (_active)
                return [.. _active.Values.Select(each => each.Fault)];
        }
    }

    /// <summary>Puts a fault on the traffic, in place of one of the same name.</summary>
    /// <param name="fault">The fault.</param>
    /// <param name="winDivertFolder">The folder with <c>WinDivert.dll</c> and <c>WinDivert64.sys</c>.</param>
    /// <param name="sparedPort">A local TCP port whose traffic is never touched, such as the host's own; 0 for none.</param>
    public void Apply(NetworkFault fault, string winDivertFolder, int sparedPort)
    {
        if (fault.LossPercent is < 0 or > 100)
            throw new ArgumentException($"A fault loses from 0 to 100% of the traffic, not {fault.LossPercent}.");
        if (fault.LatencyMs < 0 || fault.BandwidthKbps < 0)
            throw new ArgumentException("A fault's latency and bandwidth cannot be negative.");
        WinDivert.Load(winDivertFolder);
        Diversion diversion = new(fault, WinDivertFilter.For(fault, sparedPort));
        Diversion? replaced;
        lock (_active)
        {
            _active.TryGetValue(fault.Name, out replaced);
            _active[fault.Name] = diversion;
        }
        replaced?.Dispose();
    }

    /// <summary>Removes a fault by name, or every fault when null; whether there was any to remove.</summary>
    public bool Heal(string? name = null)
    {
        List<Diversion> healed;
        lock (_active)
        {
            healed =
            [
                .. _active
                    .Where(pair => name is null || string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                    .Select(pair => pair.Value),
            ];
            foreach (Diversion each in healed)
                _active.Remove(each.Fault.Name);
        }
        foreach (Diversion each in healed)
            each.Dispose();
        return healed.Count > 0;
    }

    /// <summary>Heals every fault.</summary>
    public void Dispose() => Heal();

    /// <summary>One fault's packets: taken, judged, and put back when they survive.</summary>
    private sealed class Diversion : IDisposable
    {
        private readonly IntPtr _handle;
        private readonly FaultShaper _shaper;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly SortedDictionary<(long At, long Order), (byte[] Packet, byte[] Address)> _held = [];
        private readonly Thread _taker;
        private readonly Thread? _giver;
        private long _order;
        private volatile bool _closed;

        public Diversion(NetworkFault fault, string filter)
        {
            Fault = fault;
            _shaper = new FaultShaper(fault);
            _handle = WinDivert.Open(filter);
            _taker = new Thread(Take) { IsBackground = true, Name = $"Network fault {fault.Name}" };
            if (!fault.Cut && (fault.LatencyMs > 0 || fault.BandwidthKbps > 0))
            {
                _giver = new Thread(Give) { IsBackground = true, Name = $"Network fault {fault.Name}, late packets" };
                _giver.Start();
            }
            _taker.Start();
        }

        public NetworkFault Fault { get; }

        private void Take()
        {
            byte[] buffer = new byte[65535];
            while (!_closed)
            {
                byte[] address = new byte[WinDivert.AddressSize];
                if (!WinDivert.Receive(_handle, buffer, address, out int length))
                    return;
                long? at = _shaper.When(length, WinDivert.IsOutbound(address), _clock.Elapsed.Ticks);
                if (at is not { } when)
                    continue;
                byte[] packet = new byte[length];
                Buffer.BlockCopy(buffer, 0, packet, 0, length);
                if (_giver is null)
                {
                    WinDivert.Send(_handle, packet, address);
                    continue;
                }
                lock (_held)
                {
                    _held[(when, _order++)] = (packet, address);
                    Monitor.Pulse(_held);
                }
            }
        }

        private void Give()
        {
            while (true)
            {
                (byte[] Packet, byte[] Address) due;
                lock (_held)
                {
                    while (true)
                    {
                        if (_closed)
                            return;
                        if (_held.Count == 0)
                        {
                            Monitor.Wait(_held);
                            continue;
                        }
                        KeyValuePair<(long At, long Order), (byte[] Packet, byte[] Address)> first = _held.First();
                        long wait = first.Key.At - _clock.Elapsed.Ticks;
                        if (wait > 0)
                        {
                            Monitor.Wait(_held, TimeSpan.FromTicks(Math.Max(wait, TimeSpan.TicksPerMillisecond)));
                            continue;
                        }
                        _held.Remove(first.Key);
                        due = first.Value;
                        break;
                    }
                }
                WinDivert.Send(_handle, due.Packet, due.Address);
            }
        }

        public void Dispose()
        {
            _closed = true;
            // In WinDivert's order: shut down so that the calls waiting return, let the threads finish, then close.
            WinDivert.Shutdown(_handle);
            lock (_held)
                Monitor.PulseAll(_held);
            _taker.Join(TimeSpan.FromSeconds(2));
            _giver?.Join(TimeSpan.FromSeconds(2));
            WinDivert.Close(_handle);
        }
    }
}

/// <summary>
/// What a fault does to each packet it matches: whether it is lost, and when it goes on. Packets wait for the latency,
/// then for their turn at the bandwidth, each way apart; past a second's worth of waiting for bandwidth they are lost,
/// as a full queue of a router loses them.
/// </summary>
public sealed class FaultShaper(NetworkFault fault, Func<double>? random = null)
{
    /// <summary>The longest a packet waits for bandwidth before it is lost instead.</summary>
    public static readonly TimeSpan Queue = TimeSpan.FromSeconds(1);

    private readonly Func<double> _random = random ?? new Random().NextDouble;
    private readonly long[] _free = new long[2];

    /// <summary>When a packet goes on, in ticks of the same clock as <paramref name="now"/>; null when it is lost.</summary>
    public long? When(int bytes, bool outbound, long now)
    {
        if (fault.Cut)
            return null;
        if (fault.LossPercent > 0 && _random() * 100 < fault.LossPercent)
            return null;
        long at = now + fault.LatencyMs * TimeSpan.TicksPerMillisecond;
        if (fault.BandwidthKbps <= 0)
            return at;
        int way = outbound ? 1 : 0;
        long start = Math.Max(at, _free[way]);
        if (start - at > Queue.Ticks)
            return null;
        _free[way] = start + bytes * 8L * TimeSpan.TicksPerSecond / (fault.BandwidthKbps * 1000L);
        return _free[way];
    }
}

/// <summary>A fault's traffic in WinDivert's filter language.</summary>
public static class WinDivertFilter
{
    /// <summary>The filter that matches what a fault touches, never a spared local TCP port.</summary>
    public static string For(NetworkFault fault, int sparedPort = 0)
    {
        List<string> parts =
        [
            fault.Transport switch
            {
                NetworkTransport.Tcp => "tcp",
                NetworkTransport.Udp => "udp",
                _ => "(tcp or udp)",
            },
        ];
        if (fault.Direction != NetworkDirection.Both)
            parts.Add(fault.Direction == NetworkDirection.Inbound ? "inbound" : "outbound");
        if (!fault.Loopback)
            parts.Add("not loopback");
        if ((fault.Ports ?? []).Count > 0)
        {
            string[] transports = fault.Transport switch
            {
                NetworkTransport.Tcp => ["tcp"],
                NetworkTransport.Udp => ["udp"],
                _ => ["tcp", "udp"],
            };
            parts.Add(
                "("
                    + string.Join(
                        " or ",
                        fault.Ports!.SelectMany(port =>
                            transports.SelectMany(transport =>
                                new[] { $"{transport}.SrcPort == {Number(port)}", $"{transport}.DstPort == {Number(port)}" }
                            )
                        )
                    )
                    + ")"
            );
        }
        if ((fault.Addresses ?? []).Count > 0)
        {
            foreach (string address in fault.Addresses!)
            {
                if (!System.Net.IPAddress.TryParse(address, out System.Net.IPAddress? parsed) || parsed.GetAddressBytes().Length != 4)
                    throw new ArgumentException($"A fault takes IPv4 addresses, not {address}.");
            }
            parts.Add("(" + string.Join(" or ", fault.Addresses!.Select(each => $"ip.SrcAddr == {each} or ip.DstAddr == {each}")) + ")");
        }
        // WinDivert cannot negate a bracket, and a test of a TCP field is false for a packet of another transport.
        if (sparedPort > 0)
            parts.Add($"(not tcp or (tcp.SrcPort != {Number(sparedPort)} and tcp.DstPort != {Number(sparedPort)}))");
        return string.Join(" and ", parts);
    }

    private static string Number(int port) =>
        port is > 0 and < 65536
            ? port.ToString(CultureInfo.InvariantCulture)
            : throw new ArgumentException($"A port is from 1 to 65535, not {port}.");
}

/// <summary>WinDivert's calls, from <c>WinDivert.dll</c> loaded from the folder it is given.</summary>
internal static class WinDivert
{
    /// <summary>The size of <c>WINDIVERT_ADDRESS</c> in WinDivert 2.</summary>
    public const int AddressSize = 80;

    private const int ShutdownBoth = 3;
    private const int AccessDenied = 5;

    private static readonly IntPtr Invalid = new(-1);
    private static IntPtr _library;

    public static void Load(string folder)
    {
        if (_library != IntPtr.Zero)
            return;
        string dll = Path.Combine(folder, "WinDivert.dll");
        if (
            !File.Exists(dll)
            || !File.Exists(Path.Combine(folder, Environment.Is64BitOperatingSystem ? "WinDivert64.sys" : "WinDivert32.sys"))
        )
            throw new FileNotFoundException(
                $"WinDivert.dll and its driver are not in {folder}: give the folder that has them (Clumsy's has), as a path or a catalogue app."
            );
        _library = LoadLibrary(dll);
        if (_library == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"{dll} could not be loaded.");
    }

    public static IntPtr Open(string filter)
    {
        IntPtr handle = WinDivertOpen(filter, 0, 0, 0);
        if (handle != Invalid)
            return handle;
        int error = Marshal.GetLastWin32Error();
        throw error == AccessDenied
            ? new UnauthorizedAccessException("Faults on the network need administrator rights: run the host as administrator.")
            : new Win32Exception(error, $"WinDivert did not take the filter \"{filter}\" (error {error}).");
    }

    public static bool Receive(IntPtr handle, byte[] packet, byte[] address, out int length)
    {
        bool received = WinDivertRecv(handle, packet, (uint)packet.Length, out uint read, address);
        length = (int)read;
        return received;
    }

    public static void Send(IntPtr handle, byte[] packet, byte[] address) =>
        WinDivertSend(handle, packet, (uint)packet.Length, out uint _, address);

    /// <summary>Ends what is waiting on the handle: receiving returns, nothing more is taken or sent.</summary>
    public static void Shutdown(IntPtr handle) => WinDivertShutdown(handle, ShutdownBoth);

    public static void Close(IntPtr handle) => WinDivertClose(handle);

    /// <summary>Whether a packet goes out: the <c>Outbound</c> bit of the address's flags.</summary>
    public static bool IsOutbound(byte[] address) => ((BitConverter.ToUInt32(address, 8) >> 17) & 1) != 0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string path);

    [DllImport("WinDivert.dll", CharSet = CharSet.Ansi, SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern IntPtr WinDivertOpen(string filter, int layer, short priority, ulong flags);

    [DllImport("WinDivert.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinDivertRecv(IntPtr handle, byte[] packet, uint length, out uint read, byte[] address);

    [DllImport("WinDivert.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinDivertSend(IntPtr handle, byte[] packet, uint length, out uint sent, byte[] address);

    [DllImport("WinDivert.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinDivertShutdown(IntPtr handle, int how);

    [DllImport("WinDivert.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinDivertClose(IntPtr handle);
}
