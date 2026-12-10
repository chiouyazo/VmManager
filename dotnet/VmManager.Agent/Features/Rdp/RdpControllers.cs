using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Rdp;

/// <summary>Shell profiles: which programs may be opened over RDP, and for whom.</summary>
[ApiController]
[Route("api/profiles")]
[Authorize]
public sealed class ProfilesController : ControllerBase
{
    private readonly ShellProfileService _profiles;

    public ProfilesController(ShellProfileService profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        _profiles = profiles;
    }

    /// <summary>Lists the profiles the caller may use (admins see every profile).</summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<ShellProfile>), 200)]
    public IActionResult List() => Ok(_profiles.ListFor(User, null));

    [HttpGet("{id}")]
    [ProducesResponseType(typeof(ShellProfile), 200)]
    [ProducesResponseType(404)]
    public IActionResult Get(string id)
    {
        ShellProfile? profile = _profiles.Get(id);
        return profile == null || !_profiles.IsAllowed(profile, User) ? NotFound() : Ok(profile);
    }

    [HttpPost]
    [Authorize(Policy = Permission.ProfileManage)]
    [ProducesResponseType(typeof(ShellProfile), 201)]
    [ProducesResponseType(400)]
    public IActionResult Create([FromBody] ShellProfile profile)
    {
        try
        {
            ShellProfile saved = _profiles.Save(profile, create: true);
            return Created($"/api/profiles/{saved.Id}", saved);
        }
        catch (ShellProfileException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPut("{id}")]
    [Authorize(Policy = Permission.ProfileManage)]
    [ProducesResponseType(typeof(ShellProfile), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(404)]
    public IActionResult Update(string id, [FromBody] ShellProfile profile)
    {
        if (_profiles.Get(id) == null)
            return NotFound();

        profile.Id = id;
        try
        {
            return Ok(_profiles.Save(profile, create: false));
        }
        catch (ShellProfileException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = Permission.ProfileManage)]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public IActionResult Delete(string id) => _profiles.Delete(id) ? NoContent() : NotFound();
}

/// <summary>Generates RDP files (desktop, RemoteApp, alternate shell) for a VM.</summary>
[ApiController]
[Route("api/vms/{name}")]
[Authorize]
public sealed class RdpFileController : ControllerBase
{
    private readonly ShellProfileService _profiles;
    private readonly AuthorizationService _authorization;
    private readonly VmMetadataStore _metadata;
    private readonly RdpTargetResolver _targets;
    private readonly RdpTicketStore _tickets;
    private readonly UserService _users;
    private readonly ILogger<RdpFileController> _logger;

    public RdpFileController(
        ShellProfileService profiles,
        AuthorizationService authorization,
        VmMetadataStore metadata,
        RdpTargetResolver targets,
        RdpTicketStore tickets,
        UserService users,
        ILogger<RdpFileController> logger
    )
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(tickets);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(logger);
        _profiles = profiles;
        _authorization = authorization;
        _metadata = metadata;
        _targets = targets;
        _tickets = tickets;
        _users = users;
        _logger = logger;
    }

    /// <summary>
    /// Issues a one-time login for the RDP proxy so an <c>.rdp</c> file can carry a short-lived password
    /// instead of the user's own. <c>user</c> may only be set by a service token with canSetOwner.
    /// </summary>
    [HttpPost("rdp-ticket")]
    [ProducesResponseType(typeof(RdpTicketResponse), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    [ProducesResponseType(429)]
    public IActionResult CreateTicket(string name, [FromBody] CreateRdpTicketRequest? request)
    {
        if (!_authorization.CanAccessVm(User, name, Permission.RdpConnect))
            return Forbid();

        if (request?.TtlSeconds is <= 0)
            return BadRequest(new { error = "ttlSeconds must be positive." });

        string caller = User.Identity?.Name ?? "";
        string target = caller;
        if (!string.IsNullOrWhiteSpace(request?.User))
        {
            if (!CanSetOwner)
                return Forbid();
            target = request.User.Trim();
        }

        if (_users.GetByUsername(target) == null)
            return BadRequest(
                new { error = $"'{target}' is not a vmmanager account. Pass user explicitly." }
            );

        RdpTicketIssue? ticket = _tickets.Issue(name, target, caller, request?.TtlSeconds);
        if (ticket == null)
            return StatusCode(429, new { error = "Too many active RDP tickets." });

        _logger.LogInformation(
            "RDP ticket {Ticket} issued: vm={Name}, user={Target}, issuedBy={Caller}, expires={ExpiresAt:o}",
            ticket.Username,
            name,
            target,
            caller,
            ticket.ExpiresAt
        );

        Response.Headers.CacheControl = "no-store";
        return Ok(
            new RdpTicketResponse
            {
                Username = _targets.Resolve(name, ticket.Username, Request.Host.Host).Username,
                Ticket = ticket.Secret,
                ExpiresAt = ticket.ExpiresAt,
            }
        );
    }

    private bool CanSetOwner => User.HasClaim(AuthSchemes.CanSetOwnerClaim, "true");

    /// <summary>Profiles the caller may use on this VM (role and label requirements applied).</summary>
    [HttpGet("rdp-profiles")]
    [ProducesResponseType(typeof(List<ShellProfile>), 200)]
    public IActionResult ListProfiles(string name)
    {
        if (!_authorization.CanAccessVm(User, name, Permission.RdpConnect))
            return Forbid();
        return Ok(_profiles.ListFor(User, _metadata.Get(name).Labels));
    }

    /// <summary>
    /// Downloads an <c>.rdp</c> file. <c>mode</c> is <c>desktop</c>, <c>remoteapp</c> or <c>shell</c>; the
    /// program comes from the <c>profile</c>. Admins with the profile.manage permission may pass
    /// <c>program</c>, <c>args</c> and <c>workdir</c> directly.
    /// </summary>
    [HttpGet("rdp-file")]
    [ProducesResponseType(200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    public IActionResult GetRdpFile(
        string name,
        [FromQuery] string? mode = null,
        [FromQuery] string? profile = null,
        [FromQuery] string? program = null,
        [FromQuery] string? args = null,
        [FromQuery] string? workdir = null,
        [FromQuery] string? user = null
    )
    {
        if (!_authorization.CanAccessVm(User, name, Permission.RdpConnect))
            return Forbid();

        string loginUser = User.Identity?.Name ?? "";
        if (!string.IsNullOrWhiteSpace(user))
        {
            if (!CanSetOwner)
                return Forbid();
            loginUser = user.Trim();
        }

        ShellProfile? selected = null;
        if (!string.IsNullOrWhiteSpace(profile))
        {
            selected = _profiles.Get(profile);
            if (
                selected == null
                || !selected.Enabled
                || !_profiles.IsAllowed(selected, User)
                || !ShellProfileService.MatchesLabels(selected, _metadata.Get(name).Labels)
            )
                return BadRequest(
                    new { error = $"Profile '{profile}' is not available for this VM." }
                );
        }

        RdpMode resolvedMode;
        if (!string.IsNullOrWhiteSpace(mode))
        {
            if (!Enum.TryParse(mode, true, out resolvedMode))
                return BadRequest(new { error = "mode must be desktop, remoteapp or shell." });
        }
        else
        {
            resolvedMode = selected?.Mode ?? RdpMode.Desktop;
        }

        string programValue = selected?.Program ?? "";
        string argsValue = selected?.Arguments ?? "";
        string workdirValue = selected?.WorkingDirectory ?? "";
        string displayName = selected?.Name ?? "";

        if (resolvedMode != RdpMode.Desktop && selected == null)
        {
            if (
                string.IsNullOrWhiteSpace(program)
                || !_authorization.HasPermission(User, Permission.ProfileManage)
            )
                return BadRequest(
                    new { error = "A profile is required for shell and remoteapp mode." }
                );
            programValue = program;
            argsValue = args ?? "";
            workdirValue = workdir ?? "";
        }

        (string address, string username) = _targets.Resolve(name, loginUser, Request.Host.Host);
        try
        {
            string content = RdpFileBuilder.Build(
                new RdpFileOptions
                {
                    Mode = resolvedMode,
                    Address = address,
                    Username = username,
                    Program = resolvedMode == RdpMode.Desktop ? "" : programValue,
                    Arguments = argsValue,
                    WorkingDirectory = workdirValue,
                    DisplayName = displayName,
                }
            );

            string suffix = FileSuffix(selected, resolvedMode);
            return File(
                System.Text.Encoding.UTF8.GetBytes(content),
                "application/x-rdp",
                name + suffix + ".rdp"
            );
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    private static string FileSuffix(ShellProfile? profile, RdpMode mode)
    {
        if (profile != null)
            return "-" + profile.Id;
        return mode == RdpMode.Desktop ? "" : "-" + mode.ToString().ToLowerInvariant();
    }
}
