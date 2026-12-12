using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VmManager.Agent.Auth;
using VmManager.Agent.Controllers.RequestModels;
using VmManager.Agent.Services;

namespace VmManager.Agent.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AuthController : ControllerBase
{
    private readonly UserService _userService;

    private readonly SettingsService _settings;
    private readonly LoginThrottle _throttle;

    public AuthController(UserService userService, SettingsService settings, LoginThrottle throttle)
    {
        ArgumentNullException.ThrowIfNull(userService);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(throttle);
        _userService = userService;
        _settings = settings;
        _throttle = throttle;
    }

    [HttpGet("me")]
    [ProducesResponseType(typeof(AuthenticatedUser), 200)]
    public IActionResult GetCurrentUser()
    {
        string username = User.Identity?.Name ?? "";
        bool isAdmin = User.IsInRole("Admin");

        HashSet<string> permissions = User
            .Claims.Where(c => c.Type == Permission.PermissionClaimType)
            .Select(c => c.Value)
            .ToHashSet();

        bool mustChangePassword = User.Claims.Any(c =>
            c.Type == "MustChangePassword" && c.Value == "true"
        );

        return Ok(
            new AuthenticatedUser
            {
                Username = username,
                IsAdmin = isAdmin,
                Permissions = permissions,
                MustChangePassword = mustChangePassword,
                AuthType = User.Identity?.AuthenticationType ?? "",
                TokenId = User.FindFirst(AuthSchemes.TokenIdClaim)?.Value,
                CanSetOwner = User.HasClaim(AuthSchemes.CanSetOwnerClaim, "true"),
            }
        );
    }

    [HttpPut("password")]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    public async Task<IActionResult> ChangeOwnPassword([FromBody] ChangeOwnPasswordRequest request)
    {
        string? authType = User.Identity?.AuthenticationType;
        if (authType != AuthSchemes.Cookie && authType != AuthSchemes.Basic)
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "The password can only be changed with interactive credentials." }
            );

        string username = User.Identity?.Name ?? "";
        string? passwordError = PasswordPolicy.Validate(
            request.NewPassword,
            _settings.Load().EffectiveSecurity
        );
        if (passwordError != null)
            return BadRequest(new { error = passwordError });

        string? address = HttpContext.Connection.RemoteIpAddress?.ToString();
        if (_throttle.IsBlocked(username, address, out TimeSpan retryAfter))
        {
            Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }
        if (
            !_userService.TryChangeOwnPassword(
                username,
                request.CurrentPassword,
                request.NewPassword
            )
        )
        {
            _throttle.RecordFailure(username, address);
            return BadRequest(new { error = "The current password is incorrect." });
        }

        if (authType == AuthSchemes.Cookie)
        {
            UserAccount? account = _userService.GetByUsername(username);
            if (account != null)
                await HttpContext.SignInAsync(
                    AuthSchemes.Cookie,
                    UserPrincipalFactory.Create(account),
                    new AuthenticationProperties { IsPersistent = true }
                );
        }
        return NoContent();
    }
}
