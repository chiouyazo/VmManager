using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using VmManager.Agent.Services.Helper;
using VmManager.Agent.Services.Rdp.Web;
using VmManager.Agent.Services.Rdp.Web.Models;
using VmManager.Agent.Services.Rdp.WebTunnel.Models;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Guacamole;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Routing;
using VmManager.Backends.Shared;

namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

public sealed class TunnelHandler
{
    private const string SubProtocol = "guacamole";
    private static readonly string[] AudioTypes = ["audio/L16;rate=44100,channels=2"];

    private readonly IOptionsMonitor<GuacOptions> _options;
    private readonly SettingsService _settings;
    private readonly VmAccessResolverService _resolver;
    private readonly AuthorizationService _authorization;
    private readonly IVmIpResolver _ipResolver;
    private readonly UserService _users;
    private readonly VmCredentialStore _credentials;
    private readonly IVmTrackingService _tracking;
    private readonly SessionRegistry _sessions;
    private readonly ShareStore _shares;
    private readonly GuacAccessChecker _access;
    private readonly TimeProvider _time;
    private readonly ILogger<TunnelHandler> _logger;

    public TunnelHandler(
        IOptionsMonitor<GuacOptions> options,
        SettingsService settings,
        VmAccessResolverService resolver,
        AuthorizationService authorization,
        IVmIpResolver ipResolver,
        UserService users,
        VmCredentialStore credentials,
        IVmTrackingService tracking,
        SessionRegistry sessions,
        ShareStore shares,
        GuacAccessChecker access,
        TimeProvider time,
        ILogger<TunnelHandler> logger
    )
    {
        _options = options;
        _settings = settings;
        _resolver = resolver;
        _authorization = authorization;
        _ipResolver = ipResolver;
        _users = users;
        _credentials = credentials;
        _tracking = tracking;
        _sessions = sessions;
        _shares = shares;
        _access = access;
        _time = time;
        _logger = logger;
    }

    public async Task HandleAsync(HttpContext context)
    {
        GuacOptions options = _options.CurrentValue;
        if (options.Mode == GuacdMode.Disabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!OriginCheck.IsSameOrigin(context.Request))
        {
            _logger.LogWarning(
                "Rejected tunnel with foreign origin {Origin}",
                context.Request.Headers.Origin.ToString()
            );
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        string? joinToken = context.Request.Query["join"].FirstOrDefault();
        if (!string.IsNullOrEmpty(joinToken))
        {
            await HandleJoinAsync(context, joinToken);
            return;
        }

        string? vmName = _resolver.ResolveVmNameFromHost(context.Request.Host.Host);
        if (vmName == null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        string owner = context.User.Identity?.Name ?? "";
        if (!_authorization.CanAccessVm(context.User, vmName, Permission.RdpConnect))
        {
            _logger.LogWarning("User {User} not allowed to open {Vm}", owner, vmName);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        ScreenSize size = ScreenSize.FromQuery(context.Request.Query);
        string? requestedProfile = RequestedProfile(context.Request);
        string remote = context.Connection.RemoteIpAddress?.ToString() ?? "?";

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(
            new WebSocketAcceptContext { SubProtocol = SubProtocol }
        );
        using SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        string tunnelId = Guid.NewGuid().ToString();

        bool configuredHost = options.HostOverrides.TryGetValue(vmName, out string? hostOverride);
        string? vmIp = configuredHost
            ? hostOverride
            : await _ipResolver.ResolveIpAsync(vmName, context.RequestAborted);
        if (string.IsNullOrEmpty(vmIp))
        {
            _logger.LogWarning("Cannot resolve IP for VM {Vm}", vmName);
            await RejectAsync(socket, sendLock, tunnelId, "The VM is not reachable.");
            return;
        }

        if (
            !configuredHost
            && !GuestNetworkPolicy.IsAllowed(
                vmIp,
                _settings.Load().EffectiveSecurity,
                out string rejectReason
            )
        )
        {
            _logger.LogWarning(
                "guacd connection to {Vm} refused, address {Ip} rejected: {Reason}",
                vmName,
                vmIp,
                rejectReason
            );
            await RejectAsync(
                socket,
                sendLock,
                tunnelId,
                "The VM address is not in an allowed guest network."
            );
            return;
        }

        LaunchProfile? profile = ResolveProfile(options, requestedProfile);
        if (requestedProfile != null && profile == null)
        {
            _logger.LogWarning(
                "Unknown profile {Profile} requested for {Vm}",
                requestedProfile,
                vmName
            );
            await RejectAsync(socket, sendLock, tunnelId, $"Unknown profile '{requestedProfile}'.");
            return;
        }

        VmTarget target = BuildTarget(vmIp, owner, vmName, options);

        SessionInfo session = new SessionInfo(tunnelId, vmName, owner, target.ReadOnly);
        if (!_sessions.TryAdd(session, options.MaxSessionsPerUser, options.MaxSessionsPerVm))
        {
            _logger.LogWarning("Session limit reached for {User} on {Vm}", owner, vmName);
            await RejectAsync(socket, sendLock, tunnelId, "Too many concurrent sessions.");
            return;
        }

        try
        {
            Dictionary<string, string> parameters = GuacdParameters.ForRdp(target, profile);
            GuacdExtras.Apply(parameters, target, vmName, _time.GetUtcNow(), options);

            GuacdConnection connection;
            try
            {
                connection = await GuacdConnection.OpenAsync(
                    options.Host,
                    options.Port,
                    "rdp",
                    parameters,
                    size,
                    AudioTypes,
                    target.Timezone,
                    context.RequestAborted
                );
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(
                    exception,
                    "guacd handshake for {Vm} from {Remote} failed",
                    vmName,
                    remote
                );
                await RejectAsync(socket, sendLock, tunnelId, "Connection to guacd failed.");
                return;
            }

            session.GuacdConnectionId = connection.ConnectionId;
            _logger.LogInformation(
                "Tunnel {TunnelId} opened: vm={Vm} user={User} remote={Remote} size={Width}x{Height} profile={Profile} guacd={ConnectionId}",
                tunnelId,
                vmName,
                owner,
                remote,
                size.Width,
                size.Height,
                profile?.Name ?? "-",
                connection.ConnectionId
            );

            ClaimsPrincipal principal = context.User;
            await RunAsync(
                context,
                connection,
                socket,
                sendLock,
                tunnelId,
                options,
                () => _access.CanStillConnect(principal, vmName),
                CancellationToken.None
            );
            _logger.LogInformation("Tunnel {TunnelId} closed: vm={Vm}", tunnelId, vmName);
        }
        finally
        {
            _sessions.Remove(tunnelId);
            _shares.RemoveForSession(tunnelId);
            session.Close();
        }
    }

    private async Task HandleJoinAsync(HttpContext context, string joinToken)
    {
        GuacOptions options = _options.CurrentValue;
        ScreenSize size = ScreenSize.FromQuery(context.Request.Query);

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(
            new WebSocketAcceptContext { SubProtocol = SubProtocol }
        );
        using SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        string tunnelId = Guid.NewGuid().ToString();

        if (
            !_shares.TryGet(joinToken, out ShareGrant grant)
            || !_sessions.TryGet(grant.SessionId, out SessionInfo session)
        )
        {
            await RejectAsync(socket, sendLock, tunnelId, "The share is invalid or has expired.");
            return;
        }

        bool readOnly = grant.ReadOnly || options.ReadOnly || session.ReadOnly;
        GuacdConnection connection;
        try
        {
            connection = await GuacdConnection.OpenAsync(
                options.Host,
                options.Port,
                session.GuacdConnectionId,
                new Dictionary<string, string> { ["read-only"] = readOnly ? "true" : "false" },
                size,
                AudioTypes,
                options.Timezone,
                context.RequestAborted
            );
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "guacd join for {Vm} failed", session.Vm);
            await RejectAsync(socket, sendLock, tunnelId, "Joining the session failed.");
            return;
        }

        _logger.LogInformation(
            "Join {TunnelId} opened: vm={Vm} session={Session} readOnly={ReadOnly}",
            tunnelId,
            session.Vm,
            grant.SessionId,
            readOnly
        );
        ClaimsPrincipal joiner = context.User;
        await RunAsync(
            context,
            connection,
            socket,
            sendLock,
            tunnelId,
            options,
            () => _access.IsAccountActive(joiner),
            session.JoinersToken
        );
        _logger.LogInformation("Join {TunnelId} closed: vm={Vm}", tunnelId, session.Vm);
    }

    private static string? RequestedProfile(HttpRequest request)
    {
        string? profile = request.Query["profile"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(profile) ? null : profile;
    }

    private static LaunchProfile? ResolveProfile(GuacOptions options, string? name)
    {
        if (name == null || !options.Profiles.TryGetValue(name, out GuacProfileOptions? spec))
            return null;

        return new LaunchProfile(
            name,
            spec.Mode,
            spec.Program,
            spec.WorkingDirectory,
            spec.Arguments
        );
    }

    private VmTarget BuildTarget(string vmIp, string username, string vmName, GuacOptions options)
    {
        AppSettings settings = _settings.Load();
        (string vmUser, string vmPassword) = ResolveVmCredentials(username, vmName, settings);

        string vmDomain = "";
        if (vmUser.Contains('\\'))
        {
            string[] parts = vmUser.Split('\\', 2);
            vmDomain = parts[0] == "." ? "" : parts[0];
            vmUser = parts[1];
        }

        return new VmTarget
        {
            Host = vmIp,
            Username = vmUser,
            Password = vmPassword,
            Domain = vmDomain,
            Security = options.Security,
            IgnoreCertificate = options.IgnoreCertificate,
            ServerLayout = options.ServerLayout,
            Timezone = options.Timezone,
            DisableGfx = options.DisableGfx,
            ReadOnly = options.ReadOnly,
            AllowClipboard = options.AllowClipboard,
            EnableAudio = options.EnableAudio,
            EnableDrive = options.EnableDrive,
            Recording = options.Recording,
        };
    }

    private (string VmUser, string VmPassword) ResolveVmCredentials(
        string username,
        string vmName,
        AppSettings settings
    )
    {
        (string? perUserVmUser, string? perUserVmPass) = _credentials.GetCredentials(
            vmName,
            username
        );
        if (!string.IsNullOrEmpty(perUserVmUser))
            return (perUserVmUser, perUserVmPass ?? "");

        UserAccount? account = _users.GetByUsername(username);
        if (account != null && !string.IsNullOrEmpty(account.VmUsername))
            return (account.VmUsername, account.VmPassword);

        (string? vmDefaultUser, string? vmDefaultPass) = _tracking.GetVmCredentials(vmName);
        if (!string.IsNullOrEmpty(vmDefaultUser))
            return (vmDefaultUser, vmDefaultPass ?? "");

        return (settings.DefaultVmUsername, settings.DefaultVmPassword);
    }

    private async Task RunAsync(
        HttpContext context,
        GuacdConnection connection,
        WebSocket socket,
        SemaphoreSlim sendLock,
        string tunnelId,
        GuacOptions options,
        Func<bool> stillAuthorized,
        CancellationToken revoked
    )
    {
        using (connection)
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted,
                revoked
            );

            await SendAsync(
                socket,
                sendLock,
                GuacInstruction.Create(GuacInstruction.InternalOpcode, tunnelId).Encode(),
                cts.Token
            );

            ActivityTracker activity = new ActivityTracker(_time);
            Task toBrowser = PumpGuacdToBrowserAsync(connection, socket, sendLock, cts.Token);
            Task toGuacd = PumpBrowserToGuacdAsync(
                connection,
                socket,
                sendLock,
                activity,
                cts.Token
            );
            Task watchdog = WatchIdleAsync(
                socket,
                sendLock,
                tunnelId,
                activity,
                TimeSpan.FromMinutes(options.IdleTimeoutMinutes),
                cts.Token
            );

            Task authorization = WatchAuthorizationAsync(
                socket,
                sendLock,
                tunnelId,
                stillAuthorized,
                TimeSpan.FromSeconds(options.AuthorizationRecheckSeconds),
                cts.Token
            );

            await Task.WhenAny(toBrowser, toGuacd, watchdog, authorization);
            await cts.CancelAsync();
            await Task.WhenAll(
                Observe(toBrowser),
                Observe(toGuacd),
                Observe(watchdog),
                Observe(authorization)
            );

            try
            {
                using CancellationTokenSource goodbye = new CancellationTokenSource(
                    TimeSpan.FromSeconds(1)
                );
                await connection.WriteAsync(GuacInstruction.Create("disconnect"), goodbye.Token);
            }
            catch (Exception) { }
        }

        await CloseQuietlyAsync(socket, WebSocketCloseStatus.NormalClosure);
    }

    private async Task WatchAuthorizationAsync(
        WebSocket socket,
        SemaphoreSlim sendLock,
        string tunnelId,
        Func<bool> stillAuthorized,
        TimeSpan interval,
        CancellationToken cancellationToken
    )
    {
        bool revoked = await AuthorizationWatch.WaitForRevocationAsync(
            stillAuthorized,
            interval,
            _time,
            cancellationToken
        );
        if (!revoked)
            return;

        _logger.LogInformation("Tunnel {TunnelId} closed, access was revoked", tunnelId);
        await SendAsync(
            socket,
            sendLock,
            GuacInstruction.Create("error", "Access revoked.", "521").Encode(),
            CancellationToken.None
        );
    }

    private async Task WatchIdleAsync(
        WebSocket socket,
        SemaphoreSlim sendLock,
        string tunnelId,
        ActivityTracker activity,
        TimeSpan limit,
        CancellationToken cancellationToken
    )
    {
        if (limit <= TimeSpan.Zero)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return;
        }

        TimeSpan interval = TimeSpan.FromSeconds(Math.Min(15, Math.Max(1, limit.TotalSeconds / 2)));
        while (true)
        {
            await Task.Delay(interval, cancellationToken);
            if (!activity.IsIdle(limit))
                continue;

            _logger.LogInformation("Tunnel {TunnelId} closed after idle timeout", tunnelId);
            await SendAsync(
                socket,
                sendLock,
                GuacInstruction.Create("error", "Session ended due to inactivity.", "520").Encode(),
                CancellationToken.None
            );
            return;
        }
    }

    private static async Task PumpGuacdToBrowserAsync(
        GuacdConnection connection,
        WebSocket socket,
        SemaphoreSlim sendLock,
        CancellationToken cancellationToken
    )
    {
        char[] chars = new char[GuacdConnection.MaxCharsPerRead];
        GuacInstructionParser parser = new GuacInstructionParser();
        parser.Feed(connection.TakeLeftover());
        StringBuilder batch = new StringBuilder();
        while (true)
        {
            GuacInstruction? instruction;
            while ((instruction = parser.TryRead()) != null)
                batch.Append(instruction.Encode());

            if (batch.Length > 0)
            {
                await SendAsync(socket, sendLock, batch.ToString(), cancellationToken);
                batch.Clear();
            }

            int count = await connection.ReadCharsAsync(chars, cancellationToken);
            if (count == 0)
                return;

            parser.Feed(chars.AsSpan(0, count));
        }
    }

    private static async Task PumpBrowserToGuacdAsync(
        GuacdConnection connection,
        WebSocket socket,
        SemaphoreSlim sendLock,
        ActivityTracker activity,
        CancellationToken cancellationToken
    )
    {
        byte[] buffer = new byte[8 * 1024];
        char[] chars = new char[buffer.Length + 8];
        Decoder decoder = Encoding.UTF8.GetDecoder();
        GuacInstructionParser parser = new GuacInstructionParser();

        while (true)
        {
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(
                buffer.AsMemory(),
                cancellationToken
            );
            if (result.MessageType == WebSocketMessageType.Close)
                return;
            if (result.MessageType != WebSocketMessageType.Text)
                continue;

            int count = decoder.GetChars(buffer, 0, result.Count, chars, 0);
            parser.Feed(chars.AsSpan(0, count));

            GuacInstruction? instruction;
            while ((instruction = parser.TryRead()) != null)
            {
                if (instruction.Opcode != GuacInstruction.InternalOpcode)
                {
                    if (ActivityTracker.CountsAsActivity(instruction.Opcode))
                        activity.Touch();
                    await connection.WriteAsync(instruction, cancellationToken);
                    continue;
                }

                if (instruction.Args.Count > 0 && instruction.Args[0] == "ping")
                    await SendAsync(socket, sendLock, instruction.Encode(), cancellationToken);
            }
        }
    }

    private static async Task RejectAsync(
        WebSocket socket,
        SemaphoreSlim sendLock,
        string tunnelId,
        string message
    )
    {
        await SendAsync(
            socket,
            sendLock,
            GuacInstruction.Create(GuacInstruction.InternalOpcode, tunnelId).Encode()
                + GuacInstruction.Create("error", message, "512").Encode(),
            CancellationToken.None
        );
        await CloseQuietlyAsync(socket, WebSocketCloseStatus.InternalServerError);
    }

    private static async Task SendAsync(
        WebSocket socket,
        SemaphoreSlim sendLock,
        string text,
        CancellationToken cancellationToken
    )
    {
        if (text.Length == 0)
            return;

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await sendLock.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task CloseQuietlyAsync(WebSocket socket, WebSocketCloseStatus status)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using CancellationTokenSource timeout = new CancellationTokenSource(
                    TimeSpan.FromSeconds(2)
                );
                await socket.CloseOutputAsync(status, null, timeout.Token);
            }
        }
        catch (Exception) { }
    }

    private async Task Observe(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
            when (exception is IOException or WebSocketException or ObjectDisposedException)
        {
            _logger.LogDebug(exception, "Tunnel pump ended");
        }
        catch (FormatException exception)
        {
            _logger.LogWarning(exception, "Malformed Guacamole data");
        }
    }
}
