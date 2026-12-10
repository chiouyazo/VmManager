using System.Diagnostics;
using System.Net.Sockets;

namespace VmManager.Agent.Features.Network;

public static class PortProbe
{
    public static async Task<bool> IsOpenAsync(
        string host,
        int port,
        int timeoutMs,
        CancellationToken cancellationToken
    ) => (await ProbeAsync(host, port, timeoutMs, cancellationToken)) != null;

    /// <summary>Returns the connect latency in milliseconds, or null when the port did not accept a connection in time.</summary>
    public static async Task<int?> ProbeAsync(
        string host,
        int port,
        int timeoutMs,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        timeout.CancelAfter(Math.Max(100, timeoutMs));

        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            using TcpClient tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, timeout.Token);
            return (int)watch.ElapsedMilliseconds;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }
}
