using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Machine;

/// <summary>
/// Connections that notice a computer that went away: a peer that is switched off or cut off from the network sends
/// nothing, so a connection that only waits would wait for ever. With keep-alive, Windows probes an idle connection and
/// ends it when the peer does not answer: about a minute after the last sign of life.
/// </summary>
public static class TcpKeepAlive
{
    /// <summary>How long a connection is idle before the first probe.</summary>
    public static readonly TimeSpan Idle = TimeSpan.FromSeconds(20);

    /// <summary>How long between probes; ten unanswered probes end the connection.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(4);

    private const int Probes = 10;

    /// <summary>Turns keep-alive on for a connected socket; a system that does not allow it keeps its own settings.</summary>
    public static void Enable(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
#if NET
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, (int)Idle.TotalSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, (int)Interval.TotalSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, Probes);
#else
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // tcp_keepalive: on or off, time and interval in milliseconds; Windows sends ten probes.
                byte[] values = new byte[12];
                BitConverter.GetBytes(1).CopyTo(values, 0);
                BitConverter.GetBytes((int)Idle.TotalMilliseconds).CopyTo(values, 4);
                BitConverter.GetBytes((int)Interval.TotalMilliseconds).CopyTo(values, 8);
                socket.IOControl(IOControlCode.KeepAliveValues, values, null);
            }
#endif
        }
        catch (Exception exception)
            when (exception is SocketException or ObjectDisposedException or PlatformNotSupportedException or NotSupportedException)
        {
            // The option stays as the system has it.
        }
    }

    /// <summary>
    /// Connects to a host and port, ending when <paramref name="cancellation"/> does (the connect of a client that is
    /// disposed fails), with keep-alive on; the connected client.
    /// </summary>
    internal static async Task<TcpClient> ConnectAsync(string host, int port, CancellationToken cancellation)
    {
        TcpClient client = new() { NoDelay = true };
        try
        {
            using (cancellation.Register(client.Dispose))
                await client.ConnectAsync(host, port).ConfigureAwait(false);
            Enable(client.Client);
            return client;
        }
        catch
        {
            client.Dispose();
            cancellation.ThrowIfCancellationRequested();
            throw;
        }
    }
}
