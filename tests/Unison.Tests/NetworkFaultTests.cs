using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

/// <summary>Network fault filters and packet shaping rules.</summary>
[Trait("Speed", "Fast")]
public sealed class NetworkFaultFilterTests
{
    [Fact]
    public void A_fault_matches_its_ports_addresses_and_direction_and_spares_the_host()
    {
        Assert.Equal("(tcp or udp) and not loopback", WinDivertFilter.For(new NetworkFault()));
        Assert.Equal(
            "udp and outbound and not loopback and (udp.SrcPort == 7447 or udp.DstPort == 7447) and (ip.SrcAddr == 10.0.0.2 or ip.DstAddr == 10.0.0.2)"
                + " and (not tcp or (tcp.SrcPort != 47900 and tcp.DstPort != 47900))",
            WinDivertFilter.For(
                new NetworkFault(
                    Ports: [7447],
                    Addresses: ["10.0.0.2"],
                    Direction: NetworkDirection.Outbound,
                    Transport: NetworkTransport.Udp
                ),
                47900
            )
        );
        Assert.Equal(
            "(tcp or udp) and (tcp.SrcPort == 80 or tcp.DstPort == 80 or udp.SrcPort == 80 or udp.DstPort == 80)",
            WinDivertFilter.For(new NetworkFault(Ports: [80], Loopback: true))
        );
        Assert.Throws<ArgumentException>(() => WinDivertFilter.For(new NetworkFault(Addresses: ["::1"])));
        Assert.Throws<ArgumentException>(() => WinDivertFilter.For(new NetworkFault(Ports: [70000])));
    }

    [Fact]
    public void A_fault_cuts_loses_delays_and_holds_packets_to_a_bandwidth()
    {
        long ms = TimeSpan.TicksPerMillisecond;
        Assert.Null(new FaultShaper(new NetworkFault(Cut: true)).When(100, true, 0));

        double[] draws = [0.05, 0.5];
        int draw = 0;
        FaultShaper lossy = new(new NetworkFault(LossPercent: 10), () => draws[draw++]);
        Assert.Null(lossy.When(100, true, 0));
        Assert.Equal(0L, lossy.When(100, true, 0));

        Assert.Equal(250 * ms, new FaultShaper(new NetworkFault(LatencyMs: 200)).When(100, false, 50 * ms));

        // 1000 bytes at 80 kbit/s take 100 ms; each way waits for its own turn; past a second waiting, packets are lost.
        FaultShaper narrow = new(new NetworkFault(BandwidthKbps: 80));
        Assert.Equal(100 * ms, narrow.When(1000, true, 0));
        Assert.Equal(200 * ms, narrow.When(1000, true, 0));
        Assert.Equal(100 * ms, narrow.When(1000, false, 0));
        for (int i = 0; i < 9; i++)
            narrow.When(1000, true, 0);
        Assert.Null(narrow.When(1000, true, 0));

        Assert.Equal("10% lost, 200 ms late, 80 kbit/s", new NetworkFault(LossPercent: 10, LatencyMs: 200, BandwidthKbps: 80).Effect);
        Assert.Equal("cut", new NetworkFault(Cut: true).Effect);
    }
}

/// <summary>Faults on a computer's network, programs without an endpoint, and running as administrator.</summary>
[Collection(HostCollection.Name)]
public sealed class NetworkFaultTests(HostFixture host)
{
    [Fact]
    public async Task Host_and_local_computer_report_elevation_refuse_missing_windivert_and_run_helper_programs()
    {
        await using AutomationSession session = new();
        Computer computer = await host.ConnectAsync(session);
        Assert.Equal(Elevation.IsElevated, computer.Elevated);
        Assert.Empty(await computer.NetworkFaultsAsync());

        string empty = Directory.CreateTempSubdirectory("unison-windivert-").FullName;
        try
        {
            StreamJsonRpc.RemoteInvocationException refused = await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                computer.ApplyNetworkFaultAsync(new NetworkFault(Ports: [9], Cut: true, WinDivert: empty))
            );
            Assert.Contains("WinDivert.dll", refused.Message);
        }
        finally
        {
            Directory.Delete(empty, true);
        }
        Assert.Empty(await computer.NetworkFaultsAsync());
        await computer.HealNetworkAsync();

        // Start a helper program through the host and directly on the local computer concurrently.
        int hostPort = FreePort();
        int localPort = FreePort();
        Task<HelperProgram> remoteStart = computer.StartProgramAsync(
            HostFixture.Sample,
            [ProtocolInfo.PortOption, $"{hostPort}", ProtocolInfo.WindowsOption, "background"],
            waitForPort: hostPort
        );
        Task<HelperProgram> localStart = session.ThisComputer.StartProgramAsync(
            HostFixture.Sample,
            [ProtocolInfo.PortOption, $"{localPort}", ProtocolInfo.WindowsOption, "background"],
            waitForPort: localPort
        );

        HelperProgram remoteProgram = await remoteStart;
        try
        {
            Assert.Equal("AutomationSample", remoteProgram.Running.Name);
            using (TcpClient client = new())
                await client.ConnectAsync(IPAddress.Loopback, hostPort);
            Assert.False(await remoteProgram.WaitForExitAsync(TimeSpan.Zero));
            await remoteProgram.DisposeAsync();
            Assert.True(await remoteProgram.WaitForExitAsync(TimeSpan.FromSeconds(10)));
            Assert.NotNull(remoteProgram.Running.LogFile);
        }
        finally
        {
            await remoteProgram.DisposeAsync();
        }

        await using (HelperProgram localProgram = await localStart)
        {
            using (TcpClient client = new())
                await client.ConnectAsync(IPAddress.Loopback, localPort);
            await localProgram.StopAsync();
            Assert.True(await localProgram.WaitForExitAsync(TimeSpan.FromSeconds(10)));
        }

        // A program that ends before it listens says so.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.ThisComputer.StartProgramAsync(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ["/c", "exit", "3"],
                waitForPort: FreePort()
            )
        );
    }

    private static int FreePort()
    {
        TcpListener free = new(IPAddress.Loopback, 0);
        free.Start();
        int port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        return port;
    }
}
