using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using VmManager.Agent.Services.Rdp;

namespace VmManager.Agent.Services;

public sealed class RdpProxyListener
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    private readonly RdpCredSspConnectionHandler _rdpHandler;
    private readonly ILogger<RdpProxyListener> _logger;
    private readonly ConcurrentDictionary<Task, byte> _activeConnections = new();
    private readonly RdpConnectionLimiter _limiter;
    private TcpListener? _listener;

    public RdpProxyListener(
        RdpCredSspConnectionHandler rdpHandler,
        RdpConnectionLimiter limiter,
        ILogger<RdpProxyListener> logger
    )
    {
        ArgumentNullException.ThrowIfNull(rdpHandler);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(logger);
        _rdpHandler = rdpHandler;
        _limiter = limiter;
        _logger = logger;
    }

    public async Task StartAsync(int port, CancellationToken cancellationToken)
    {
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        _logger.LogInformation("RDP proxy listening on port {Port}", port);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception acceptEx)
                {
                    _logger.LogError(acceptEx, "RDP proxy accept failed");
                    continue;
                }

                string? address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString();
                IDisposable? lease = _limiter.TryAcquire(address);
                if (lease == null)
                {
                    _logger.LogWarning(
                        "RDP proxy at capacity; rejecting connection from {Remote}",
                        client.Client.RemoteEndPoint
                    );
                    client.Dispose();
                    continue;
                }

                ProxySocketTuning.Apply(client.Client, _logger);

                _logger.LogInformation(
                    "RDP proxy accepted TCP connection from {Remote}",
                    client.Client.RemoteEndPoint
                );
                TrackConnection(client, address, lease, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RDP proxy listener loop crashed");
        }
        finally
        {
            _listener.Stop();
            await DrainAsync();
            _logger.LogInformation("RDP proxy stopped");
        }
    }

    private void TrackConnection(
        TcpClient client,
        string? address,
        IDisposable lease,
        CancellationToken cancellationToken
    )
    {
        Task task = HandleConnectionAsync(client, address, cancellationToken);
        _activeConnections.TryAdd(task, 0);
        _ = task.ContinueWith(
            completed =>
            {
                _activeConnections.TryRemove(completed, out _);
                lease.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private async Task DrainAsync()
    {
        Task[] pending = _activeConnections.Keys.ToArray();
        if (pending.Length == 0)
            return;

        _logger.LogInformation(
            "Waiting for {Count} active RDP connection(s) to drain...",
            pending.Length
        );
        try
        {
            await Task.WhenAll(pending).WaitAsync(DrainTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Drain timed out; {Count} connection(s) still active",
                _activeConnections.Count
            );
        }
        catch
        {
            // Individual connection failures are already logged by HandleConnectionAsync.
        }
    }

    private async Task HandleConnectionAsync(
        TcpClient client,
        string? address,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                await _rdpHandler.HandleConnectionAsync(stream, address, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "RDP proxy connection from {Remote} failed", address);
        }
    }
}
