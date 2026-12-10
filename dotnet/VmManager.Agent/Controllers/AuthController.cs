using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VmManager.Agent.Services;

namespace VmManager.Agent.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AuthController : ControllerBase
{
    private readonly UserService _userService;

    private readonly SettingsService _settings;

    public AuthController(UserService userService, SettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(userService);
        ArgumentNullException.ThrowIfNull(settings);
        _userService = userService;
        _settings = settings;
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
    public IActionResult ChangeOwnPassword([FromBody] ChangePasswordRequest request)
    {
        string username = User.Identity?.Name ?? "";
        string? passwordError = PasswordPolicy.Validate(
            request.NewPassword,
            _settings.Load().EffectiveSecurity
        );
        if (passwordError != null)
            return BadRequest(new { error = passwordError });

        _userService.ChangePassword(username, request.NewPassword);
        return NoContent();
    }
}
