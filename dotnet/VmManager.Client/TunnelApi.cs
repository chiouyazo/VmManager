using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace VmManager.Client;

/// <summary>A local TCP listener forwarding every connection through the agent to a VM port.</summary>
public sealed class TunnelForwarder : IAsyncDisposable
{
    private const int BufferSize = 64 * 1024;

    private readonly TcpListener _listener;
    private readonly Func<CancellationToken, Task<WebSocket>> _connect;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private readonly List<Task> _connections = [];
    private readonly object _lock = new object();
    private readonly Task _acceptLoop;

    internal TunnelForwarder(
        IPAddress address,
        int port,
        Func<CancellationToken, Task<WebSocket>> connect
    )
    {
        _connect = connect;
        _listener = new TcpListener(address, port);
        _listener.Start();
        LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int LocalPort { get; }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();

        Task[] pending;
        lock (_lock)
        {
            pending = [.. _connections];
        }

        try
        {
            await Task.WhenAll([_acceptLoop, .. pending]);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token);
                Task task = HandleAsync(client);
                lock (_lock)
                {
                    _connections.RemoveAll(t => t.IsCompleted);
                    _connections.Add(task);
                }
            }
        }
        catch (Exception ex)
            when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Listener stopped.
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using WebSocket socket = await _connect(_cts.Token);
                NetworkStream stream = client.GetStream();
                using CancellationTokenSource linked =
                    CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);

                Task up = PumpTcpToSocketAsync(stream, socket, linked.Token);
                Task down = PumpSocketToTcpAsync(socket, stream, linked.Token);
                await Task.WhenAny(up, down);
                await linked.CancelAsync();
                try
                {
                    await Task.WhenAll(up, down);
                }
                catch (Exception ex)
                    when (ex is OperationCanceledException or IOException or WebSocketException)
                {
                    // The other direction ended.
                }
            }
            catch (Exception ex)
                when (ex
                        is OperationCanceledException
                            or IOException
                            or WebSocketException
                            or VmManagerApiException
                )
            {
                // Connection failed or was closed.
            }
        }
    }

    private static async Task PumpTcpToSocketAsync(
        NetworkStream stream,
        WebSocket socket,
        CancellationToken ct
    )
    {
        byte[] buffer = new byte[BufferSize];
        while (!ct.IsCancellationRequested)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), ct);
            if (read == 0)
            {
                await socket.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "closed",
                    CancellationToken.None
                );
                return;
            }
            await socket.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Binary, true, ct);
        }
    }

    private static async Task PumpSocketToTcpAsync(
        WebSocket socket,
        NetworkStream stream,
        CancellationToken ct
    )
    {
        byte[] buffer = new byte[BufferSize];
        while (!ct.IsCancellationRequested)
        {
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return;
            if (result.Count > 0)
                await stream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
        }
    }
}

/// <summary>TCP tunnels to VM ports through the agent.</summary>
public sealed class TunnelApi
{
    private readonly VmManagerClient _client;

    internal TunnelApi(VmManagerClient client)
    {
        _client = client;
    }

    /// <summary>Opens a raw WebSocket to a VM port (binary frames carry the TCP stream).</summary>
    public async Task<WebSocket> OpenAsync(
        string vmName,
        int port,
        CancellationToken cancellationToken = default
    )
    {
        Uri uri = BuildUri(vmName, $"port={port}");
        return await ConnectAsync(uri, cancellationToken);
    }

    /// <summary>Opens a WebSocket to a registered endpoint of the VM.</summary>
    public async Task<WebSocket> OpenEndpointAsync(
        string vmName,
        string endpointName,
        CancellationToken cancellationToken = default
    )
    {
        Uri uri = BuildUri(vmName, "endpoint=" + ApiTransport.Escape(endpointName));
        return await ConnectAsync(uri, cancellationToken);
    }

    /// <summary>
    /// Listens on <paramref name="localPort"/> (0 picks a free one) and forwards each connection to
    /// <paramref name="remotePort"/> on the VM.
    /// </summary>
    public Task<TunnelForwarder> ForwardAsync(
        string vmName,
        int remotePort,
        int localPort = 0,
        string localAddress = "127.0.0.1",
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        TunnelForwarder forwarder = new TunnelForwarder(
            IPAddress.Parse(localAddress),
            localPort,
            ct => OpenAsync(vmName, remotePort, ct)
        );
        return Task.FromResult(forwarder);
    }

    private Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        WebSocketConnector connector = _client.Options.WebSocketConnector ?? DefaultConnectAsync;
        return connector(uri, _client.Authorization, cancellationToken);
    }

    private Uri BuildUri(string vmName, string query)
    {
        UriBuilder builder = new UriBuilder(
            new Uri(_client.BaseAddress, $"api/vms/{ApiTransport.Escape(vmName)}/tunnel")
        )
        {
            Query = query,
        };
        builder.Scheme = builder.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        return builder.Uri;
    }

    private static async Task<WebSocket> DefaultConnectAsync(
        Uri uri,
        System.Net.Http.Headers.AuthenticationHeaderValue? authorization,
        CancellationToken cancellationToken
    )
    {
        ClientWebSocket socket = new ClientWebSocket();
        if (authorization != null)
            socket.Options.SetRequestHeader("Authorization", authorization.ToString());

        try
        {
            await socket.ConnectAsync(uri, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
