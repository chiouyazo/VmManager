using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using VmManager.Agent.Features.Tunnel;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class TunnelTests : IntegrationTestBase
{
    public TunnelTests(AgentFixture fixture)
        : base(fixture) { }

    private sealed class EchoServer : IDisposable
    {
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Task _loop;
        private int _connections;

        public EchoServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = AcceptAsync();
        }

        public int Port { get; }
        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    Interlocked.Increment(ref _connections);
                    _ = Task.Run(() => EchoAsync(client));
                }
            }
            catch (Exception ex)
                when (ex is OperationCanceledException or ObjectDisposedException or SocketException
                )
            {
                // Stopped.
            }
        }

        private static async Task EchoAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    byte[] buffer = new byte[16 * 1024];
                    int read;
                    while ((read = await stream.ReadAsync(buffer)) > 0)
                        await stream.WriteAsync(buffer.AsMemory(0, read));
                }
                catch (IOException)
                {
                    // Peer closed.
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    private static async Task<byte[]> EchoRoundTripAsync(WebSocket socket, byte[] payload)
    {
        await socket.SendAsync(payload, WebSocketMessageType.Binary, true, CancellationToken.None);
        byte[] received = new byte[payload.Length];
        int total = 0;
        byte[] chunk = new byte[64 * 1024];
        while (total < payload.Length)
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(
                chunk,
                CancellationToken.None
            );
            if (result.MessageType == WebSocketMessageType.Close)
                break;
            Array.Copy(chunk, 0, received, total, result.Count);
            total += result.Count;
        }
        return received[..total];
    }

    [Fact]
    public async Task Bytes_travel_both_ways_through_the_tunnel()
    {
        using EchoServer echo = new EchoServer();
        string vm = await CreateVmAsync();

        using WebSocket socket = await Admin.Tunnel.OpenAsync(vm, echo.Port);
        byte[] reply = await EchoRoundTripAsync(socket, "hello tunnel"u8.ToArray());

        reply.Should().Equal("hello tunnel"u8.ToArray());
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task Upstream_close_after_reply_delivers_the_reply_and_a_clean_close()
    {
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            byte[] reply = new byte[200_000];
            Random.Shared.NextBytes(reply);
            Task server = Task.Run(async () =>
            {
                using TcpClient client = await listener.AcceptTcpClientAsync();
                NetworkStream stream = client.GetStream();
                byte[] request = new byte[16];
                _ = await stream.ReadAsync(request);
                await stream.WriteAsync(reply);
            });
            string vm = await CreateVmAsync();

            for (int round = 0; round < 1; round++)
            {
                using WebSocket socket = await Admin.Tunnel.OpenAsync(vm, port);
                await socket.SendAsync(
                    "go"u8.ToArray(),
                    WebSocketMessageType.Binary,
                    true,
                    CancellationToken.None
                );

                using MemoryStream received = new MemoryStream();
                byte[] chunk = new byte[64 * 1024];
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(chunk, CancellationToken.None);
                    if (result.MessageType != WebSocketMessageType.Close)
                        received.Write(chunk, 0, result.Count);
                } while (result.MessageType != WebSocketMessageType.Close);

                received.ToArray().Should().Equal(reply);
                await socket.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "done",
                    CancellationToken.None
                );
            }

            await server;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Large_payloads_are_transferred_intact()
    {
        using EchoServer echo = new EchoServer();
        string vm = await CreateVmAsync();
        byte[] payload = new byte[1_500_000];
        new Random(3).NextBytes(payload);

        using WebSocket socket = await Admin.Tunnel.OpenAsync(vm, echo.Port);
        byte[] reply = await EchoRoundTripAsync(socket, payload);

        reply.Should().Equal(payload);
    }

    [Fact]
    public async Task Many_connections_can_run_in_parallel()
    {
        using EchoServer echo = new EchoServer();
        string vm = await CreateVmAsync();

        Task<bool>[] tasks = Enumerable
            .Range(0, 12)
            .Select(async i =>
            {
                using WebSocket socket = await Admin.Tunnel.OpenAsync(vm, echo.Port);
                byte[] payload = new byte[20_000];
                new Random(i).NextBytes(payload);
                return (await EchoRoundTripAsync(socket, payload)).AsSpan().SequenceEqual(payload);
            })
            .ToArray();

        (await Task.WhenAll(tasks)).Should().OnlyContain(ok => ok);
        echo.Connections.Should().Be(12);
    }

    [Fact]
    public async Task Closing_the_websocket_closes_the_tcp_connection()
    {
        using EchoServer echo = new EchoServer();
        string vm = await CreateVmAsync();
        TunnelService service = Resolve<TunnelService>();

        using (WebSocket socket = await Admin.Tunnel.OpenAsync(vm, echo.Port))
        {
            await EchoRoundTripAsync(socket, [1, 2, 3]);
            service.ActiveCount.Should().BeGreaterThan(0);
            await socket.CloseAsync(
                WebSocketCloseStatus.NormalClosure,
                "bye",
                CancellationToken.None
            );
        }

        await AgentFixture.UntilAsync(() => Task.FromResult(service.ActiveCount == 0));
        service.TotalOpened.Should().BeGreaterThan(0);
        service.BytesToVm.Should().BeGreaterThanOrEqualTo(3);
        service.BytesFromVm.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task Connection_refused_is_reported_as_bad_gateway()
    {
        TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        string vm = await CreateVmAsync();

        Func<Task> act = () => Admin.Tunnel.OpenAsync(vm, closedPort);

        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("502");
    }

    [Fact]
    public async Task Plain_http_requests_are_rejected()
    {
        string vm = await CreateVmAsync();

        HttpResponseMessage response = await Http().GetAsync($"/api/vms/{vm}/tunnel?port=80");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Invalid_ports_and_unknown_endpoints_are_bad_requests()
    {
        string vm = await CreateVmAsync();

        Func<Task> badPort = () => Admin.Tunnel.OpenAsync(vm, 0);
        Func<Task> unknownEndpoint = () => Admin.Tunnel.OpenEndpointAsync(vm, "nope");

        (await badPort.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("400");
        (await unknownEndpoint.Should().ThrowAsync<Exception>())
            .Which.Message.Should()
            .Contain("400");
    }

    [Fact]
    public async Task Registered_endpoints_can_be_used_by_name()
    {
        using EchoServer echo = new EchoServer();
        string vm = await CreateVmAsync();
        await Admin.Vms.SetEndpointsAsync(vm, [new VmEndpoint { Name = "echo", Port = echo.Port }]);

        using WebSocket socket = await Admin.Tunnel.OpenEndpointAsync(vm, "echo");

        (await EchoRoundTripAsync(socket, [9, 8, 7])).Should().Equal(9, 8, 7);
    }

    [Fact]
    public async Task Registered_only_mode_blocks_arbitrary_ports()
    {
        using EchoServer echo = new EchoServer();
        string vm = await CreateVmAsync();
        using SettingsServiceScope _ = ChangeSettings(s => s.TunnelRegisteredEndpointsOnly = true);

        Func<Task> blocked = () => Admin.Tunnel.OpenAsync(vm, echo.Port);
        (await blocked.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("403");

        await Admin.Vms.SetEndpointsAsync(vm, [new VmEndpoint { Name = "echo", Port = echo.Port }]);
        using WebSocket allowed = await Admin.Tunnel.OpenAsync(vm, echo.Port);

        (await EchoRoundTripAsync(allowed, [1])).Should().Equal(1);
    }

    [Fact]
    public async Task The_tunnel_permission_and_vm_access_are_required()
    {
        using EchoServer echo = new EchoServer();
        string owner = NewUser(Permission.VmTunnel, Permission.VmViewOwn);
        string noPermission = NewUser(Permission.VmViewOwn);
        string stranger = NewUser(Permission.VmTunnel, Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner);
        string noPermissionVm = await CreateVmAsync(noPermission);

        using WebSocket ok = await ClientFor(owner).Tunnel.OpenAsync(vm, echo.Port);
        Func<Task> denied = () =>
            ClientFor(noPermission).Tunnel.OpenAsync(noPermissionVm, echo.Port);
        Func<Task> foreign = () => ClientFor(stranger).Tunnel.OpenAsync(vm, echo.Port);

        (await EchoRoundTripAsync(ok, [5])).Should().Equal(5);
        (await denied.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("403");
        (await foreign.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("403");
    }

    [Fact]
    public async Task Bearer_tokens_work_through_the_query_string_for_websockets()
    {
        using EchoServer echo = new EchoServer();
        string vm = await CreateVmAsync();
        string token = await CreateTokenAsync(null);
        WebSocketClient client = Fx.Factory.Server.CreateWebSocketClient();

        using WebSocket socket = await client.ConnectAsync(
            new Uri($"ws://localhost/api/vms/{vm}/tunnel?port={echo.Port}&access_token={token}"),
            CancellationToken.None
        );

        (await EchoRoundTripAsync(socket, [4, 2])).Should().Equal(4, 2);
    }

    [Fact]
    public async Task Unauthenticated_websockets_are_rejected()
    {
        string vm = await CreateVmAsync();
        WebSocketClient client = Fx.Factory.Server.CreateWebSocketClient();

        Func<Task> act = () =>
            client.ConnectAsync(
                new Uri($"ws://localhost/api/vms/{vm}/tunnel?port=80"),
                CancellationToken.None
            );

        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("401");
    }

    [Fact]
    public async Task Query_string_tokens_are_ignored_for_plain_http_requests()
    {
        string token = await CreateTokenAsync(null);
        HttpClient anonymous = Fx.Factory.CreateClient();

        HttpResponseMessage response = await anonymous.GetAsync($"/api/vms?access_token={token}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Local_forwarder_bridges_a_tcp_port_to_the_vm_port()
    {
        using EchoServer echo = new EchoServer();
        string vm = await CreateVmAsync();

        await using TunnelForwarder forwarder = await Admin.Tunnel.ForwardAsync(vm, echo.Port);
        using TcpClient client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, forwarder.LocalPort);
        NetworkStream stream = client.GetStream();
        byte[] payload = new byte[200_000];
        new Random(11).NextBytes(payload);
        Task write = stream.WriteAsync(payload).AsTask();
        byte[] reply = new byte[payload.Length];
        int total = 0;
        using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (total < reply.Length)
        {
            int read = await stream.ReadAsync(reply.AsMemory(total), cts.Token);
            if (read == 0)
                break;
            total += read;
        }
        await write;

        total.Should().Be(payload.Length);
        reply.Should().Equal(payload);
    }
}
