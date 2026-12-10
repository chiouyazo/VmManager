using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VmManager.Backends.Shared;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Tunnel;

/// <summary>Tracks open tunnels and moves bytes between a WebSocket and a TCP connection.</summary>
public sealed class TunnelService
{
    private const int BufferSize = 64 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger<TunnelService> _logger;
    private long _active;
    private long _totalOpened;
    private long _bytesToVm;
    private long _bytesFromVm;

    public TunnelService(ILogger<TunnelService> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public long ActiveCount => Interlocked.Read(ref _active);
    public long TotalOpened => Interlocked.Read(ref _totalOpened);
    public long BytesToVm => Interlocked.Read(ref _bytesToVm);
    public long BytesFromVm => Interlocked.Read(ref _bytesFromVm);

    public async Task<TcpClient> ConnectAsync(
        string host,
        int port,
        CancellationToken cancellationToken
    )
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        timeout.CancelAfter(ConnectTimeout);

        TcpClient tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(host, port, timeout.Token);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _perUser =
        new System.Collections.Concurrent.ConcurrentDictionary<string, int>(
            StringComparer.OrdinalIgnoreCase
        );

    /// <summary>Reserves a tunnel slot for the user, or returns null when the limit is reached.</summary>
    public IDisposable? TryAcquire(string user, int limit)
    {
        if (limit > 0)
        {
            int count = _perUser.AddOrUpdate(user, 1, (_, current) => current + 1);
            if (count > limit)
            {
                Release(user);
                return null;
            }
        }
        else
        {
            _perUser.AddOrUpdate(user, 1, (_, current) => current + 1);
        }
        return new Lease(this, user);
    }

    public int ActiveFor(string user) => _perUser.GetValueOrDefault(user);

    private void Release(string user) =>
        _perUser.AddOrUpdate(user, 0, (_, current) => Math.Max(0, current - 1));

    private sealed class Lease : IDisposable
    {
        private readonly TunnelService _owner;
        private readonly string _user;
        private int _released;

        public Lease(TunnelService owner, string user)
        {
            _owner = owner;
            _user = user;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                _owner.Release(_user);
        }
    }

    private sealed class Activity
    {
        private long _ticks = Environment.TickCount64;

        public void Touch() => Interlocked.Exchange(ref _ticks, Environment.TickCount64);

        public TimeSpan Idle =>
            TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _ticks));
    }

    public async Task PumpAsync(
        WebSocket socket,
        TcpClient tcp,
        string description,
        CancellationToken cancellationToken,
        TimeSpan idleTimeout = default,
        Func<bool>? stillAuthorized = null
    )
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(tcp);

        Interlocked.Increment(ref _active);
        Interlocked.Increment(ref _totalOpened);
        _logger.LogInformation("Tunnel opened: {Description}", description);

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        NetworkStream stream = tcp.GetStream();
        Activity activity = new Activity();

        Task up = PumpWebSocketToTcpAsync(socket, stream, activity, cts.Token);
        Task down = PumpTcpToWebSocketAsync(stream, socket, activity, cts.Token);
        Task watchdog = WatchAsync(activity, idleTimeout, stillAuthorized, description, cts.Token);

        try
        {
            await Task.WhenAny(up, down, watchdog);
            if (down.IsCompletedSuccessfully)
                await Task.WhenAny(up, Task.Delay(CloseHandshakeTimeout, CancellationToken.None));
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await Task.WhenAll(up, down, watchdog);
            }
            catch (Exception ex)
                when (ex
                        is OperationCanceledException
                            or IOException
                            or WebSocketException
                            or ObjectDisposedException
                )
            {
                // Normal teardown of the other direction.
            }

            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseOutputAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "closed",
                        CancellationToken.None
                    );
                }
                catch (WebSocketException)
                {
                    // Peer already gone.
                }
            }

            Interlocked.Decrement(ref _active);
            _logger.LogInformation("Tunnel closed: {Description}", description);
        }
    }

    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CloseHandshakeTimeout = TimeSpan.FromSeconds(5);

    private async Task WatchAsync(
        Activity activity,
        TimeSpan idleTimeout,
        Func<bool>? stillAuthorized,
        string description,
        CancellationToken ct
    )
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(
                    idleTimeout > TimeSpan.Zero && idleTimeout < WatchInterval * 2
                        ? idleTimeout / 2
                        : WatchInterval,
                    ct
                );
                if (idleTimeout > TimeSpan.Zero && activity.Idle > idleTimeout)
                {
                    _logger.LogInformation("Tunnel idle timeout: {Description}", description);
                    return;
                }
                if (stillAuthorized != null && !stillAuthorized())
                {
                    _logger.LogInformation(
                        "Tunnel closed, credentials no longer valid: {Description}",
                        description
                    );
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Tunnel finished.
        }
    }

    private async Task PumpWebSocketToTcpAsync(
        WebSocket socket,
        NetworkStream stream,
        Activity activity,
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
            {
                await stream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
                Interlocked.Add(ref _bytesToVm, result.Count);
                activity.Touch();
            }
        }
    }

    private async Task PumpTcpToWebSocketAsync(
        NetworkStream stream,
        WebSocket socket,
        Activity activity,
        CancellationToken ct
    )
    {
        byte[] buffer = new byte[BufferSize];
        while (!ct.IsCancellationRequested)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), ct);
            if (read == 0)
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", ct);
                return;
            }
            await socket.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Binary, true, ct);
            Interlocked.Add(ref _bytesFromVm, read);
            activity.Touch();
        }
    }
}

/// <summary>
/// Authenticated TCP tunnel to a VM port over a WebSocket. Each binary frame carries raw bytes
/// of the TCP stream. Authenticate with a Bearer header or the <c>access_token</c> query parameter.
/// </summary>
[ApiController]
[Route("api/vms/{name}/tunnel")]
[Authorize(Policy = Permission.VmTunnel)]
public sealed class TunnelController : ControllerBase
{
    private readonly TunnelService _tunnels;
    private readonly AuthorizationService _authorization;
    private readonly IVmIpResolver _ipResolver;
    private readonly VmMetadataStore _metadata;
    private readonly SettingsService _settings;
    private readonly ApiTokenService _tokens;
    private readonly UserService _users;
    private readonly ILogger<TunnelController> _logger;

    public TunnelController(
        TunnelService tunnels,
        AuthorizationService authorization,
        IVmIpResolver ipResolver,
        VmMetadataStore metadata,
        SettingsService settings,
        ApiTokenService tokens,
        UserService users,
        ILogger<TunnelController> logger
    )
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(users);
        _tokens = tokens;
        _users = users;
        ArgumentNullException.ThrowIfNull(tunnels);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(ipResolver);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _tunnels = tunnels;
        _authorization = authorization;
        _ipResolver = ipResolver;
        _metadata = metadata;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Opens the tunnel. Use <c>port</c> or the name of a registered endpoint (<c>endpoint</c>).</summary>
    [HttpGet]
    [ProducesResponseType(101)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    [ProducesResponseType(409)]
    [ProducesResponseType(502)]
    public async Task<IActionResult> Connect(
        string name,
        [FromQuery] int? port = null,
        [FromQuery] string? endpoint = null,
        CancellationToken cancellationToken = default
    )
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
            return BadRequest(new { error = "This endpoint requires a WebSocket upgrade." });
        if (!_authorization.CanAccessVm(User, name, Permission.VmTunnel))
            return Forbid();

        VmMetadata metadata = _metadata.Get(name);
        int targetPort;
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            VmEndpoint? registered = metadata.Endpoints.Find(e =>
                string.Equals(e.Name, endpoint, StringComparison.OrdinalIgnoreCase)
            );
            if (registered == null)
                return BadRequest(
                    new { error = $"Endpoint '{endpoint}' is not registered on this VM." }
                );
            targetPort = registered.Port;
        }
        else if (port is >= 1 and <= 65535)
        {
            targetPort = port.Value;
            if (
                _settings.Load().TunnelRegisteredEndpointsOnly
                && !metadata.Endpoints.Any(e => e.Port == targetPort)
            )
                return StatusCode(
                    StatusCodes.Status403Forbidden,
                    new { error = "Only registered endpoints may be tunnelled on this agent." }
                );
        }
        else
        {
            return BadRequest(new { error = "port (1-65535) or endpoint is required." });
        }

        string? ip = await _ipResolver.ResolveIpAsync(name, cancellationToken);
        if (string.IsNullOrWhiteSpace(ip))
            return Conflict(new { error = $"VM '{name}' has no IP address. Is it running?" });

        SecuritySettings security = _settings.Load().EffectiveSecurity;
        if (!GuestNetworkPolicy.IsAllowed(ip, security, out string rejectReason))
        {
            _logger.LogWarning(
                "Tunnel to {VmName} refused, address {Ip} rejected: {Reason}",
                name,
                ip,
                rejectReason
            );
            return Conflict(
                new { error = $"The address of VM '{name}' is not an allowed guest address." }
            );
        }

        string caller = User.Identity?.Name ?? "";
        using IDisposable? lease = _tunnels.TryAcquire(caller, security.MaxTunnelsPerUser);
        if (lease == null)
            return StatusCode(
                StatusCodes.Status429TooManyRequests,
                new { error = $"At most {security.MaxTunnelsPerUser} concurrent tunnels per user." }
            );

        TcpClient tcp;
        try
        {
            tcp = await _tunnels.ConnectAsync(ip, targetPort, cancellationToken);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            _logger.LogInformation(ex, "Tunnel to {VmName}:{Port} failed", name, targetPort);
            return StatusCode(
                StatusCodes.Status502BadGateway,
                new { error = $"Could not connect to {name}:{targetPort}." }
            );
        }

        string? tokenId = User.FindFirst(AuthSchemes.TokenIdClaim)?.Value;
        using (tcp)
        {
            using WebSocket socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
            await _tunnels.PumpAsync(
                socket,
                tcp,
                $"{User.Identity?.Name} -> {name}:{targetPort} ({ip})",
                HttpContext.RequestAborted,
                TimeSpan.FromSeconds(Math.Max(0, security.TunnelIdleTimeoutSeconds)),
                () => IsStillAuthorized(tokenId, caller)
            );
        }

        return new EmptyResult();
    }

    private bool IsStillAuthorized(string? tokenId, string username)
    {
        if (tokenId != null)
            return _tokens.IsActive(tokenId);
        return string.IsNullOrEmpty(username) || _users.GetByUsername(username) != null;
    }
}
