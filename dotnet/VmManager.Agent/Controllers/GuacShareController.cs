using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using VmManager.Agent.Services.Rdp.Web;
using VmManager.Agent.Services.Rdp.WebTunnel;
using VmManager.Agent.Services.Rdp.WebTunnel.Models;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

namespace VmManager.Agent.Controllers;

[ApiController]
[Route("api/guac/share")]
[Authorize]
public sealed class GuacShareController : ControllerBase
{
    private readonly SessionRegistry _sessions;
    private readonly ShareStore _shares;
    private readonly AuthorizationService _authorization;
    private readonly IOptionsMonitor<GuacOptions> _options;

    public GuacShareController(
        SessionRegistry sessions,
        ShareStore shares,
        AuthorizationService authorization,
        IOptionsMonitor<GuacOptions> options
    )
    {
        _sessions = sessions;
        _shares = shares;
        _authorization = authorization;
        _options = options;
    }

    [HttpPost]
    public IActionResult Create([FromBody] ShareRequest request)
    {
        GuacOptions options = _options.CurrentValue;
        if (options.Mode == GuacdMode.Disabled)
            return NotFound();

        string user = User.Identity?.Name ?? "";
        if (
            !_sessions.TryGet(request.Tunnel, out SessionInfo session)
            || !string.Equals(session.Owner, user, StringComparison.Ordinal)
        )
            return NotFound();

        if (!_authorization.CanAccessVm(User, session.Vm, Permission.RdpConnect))
            return Forbid();

        int minutes = Math.Max(1, options.ShareTtlMinutes);
        string? token = _shares.Create(
            session.TunnelId,
            request.ReadOnly || options.ReadOnly || session.ReadOnly,
            TimeSpan.FromMinutes(minutes),
            options.MaxSharesPerSession
        );
        if (token == null)
            return StatusCode(
                StatusCodes.Status429TooManyRequests,
                new { error = "Too many active share links for this session." }
            );

        string url = $"{Request.Scheme}://{Request.Host}/?join={token}";
        return Ok(new ShareResponse(url, minutes));
    }

    [HttpDelete]
    public IActionResult Revoke([FromBody] ShareRevokeRequest request)
    {
        if (_options.CurrentValue.Mode == GuacdMode.Disabled)
            return NotFound();

        string user = User.Identity?.Name ?? "";
        if (
            !_sessions.TryGet(request.Tunnel, out SessionInfo session)
            || !string.Equals(session.Owner, user, StringComparison.Ordinal)
        )
            return NotFound();

        _shares.RemoveForSession(session.TunnelId);
        session.DisconnectJoiners();
        return NoContent();
    }
}
