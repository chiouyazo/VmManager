using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VmManager.Agent.Auth;
using VmManager.Agent.Controllers.RequestModels;
using VmManager.Agent.Services;
using VmManager.Contracts.Models;

namespace VmManager.Agent.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = Permission.UsersManage)]
public class UsersController : ControllerBase
{
    private readonly UserService _userService;
    private readonly VmSharingService _sharingService;
    private readonly QuotaService _quotaService;
    private readonly EmailService _emailService;
    private readonly SettingsService _settingsService;
    private readonly ILogger<UsersController> _logger;

    public UsersController(
        UserService userService,
        VmSharingService sharingService,
        QuotaService quotaService,
        EmailService emailService,
        SettingsService settingsService,
        ILogger<UsersController> logger
    )
    {
        ArgumentNullException.ThrowIfNull(userService);
        ArgumentNullException.ThrowIfNull(sharingService);
        ArgumentNullException.ThrowIfNull(quotaService);
        ArgumentNullException.ThrowIfNull(emailService);
        ArgumentNullException.ThrowIfNull(settingsService);
        ArgumentNullException.ThrowIfNull(logger);
        _settingsService = settingsService;
        _userService = userService;
        _sharingService = sharingService;
        _quotaService = quotaService;
        _emailService = emailService;
        _logger = logger;
    }

    private UserAccount Actor => UserActors.FromPrincipal(_userService, User);

    [HttpGet]
    [ProducesResponseType(typeof(List<AuthenticatedUser>), 200)]
    public IActionResult ListUsers()
    {
        List<UserAccount> users = _userService.GetAll();
        List<AuthenticatedUser> result = users
            .Select(u => new AuthenticatedUser
            {
                Username = u.Username,
                IsAdmin = u.IsAdmin,
                Permissions = u.IsAdmin ? Permission.All : u.Permissions,
                Email = u.Email,
                MaxVms = u.MaxVms,
            })
            .ToList();

        return Ok(result);
    }

    [HttpPost]
    [ProducesResponseType(typeof(AuthenticatedUser), 201)]
    [ProducesResponseType(400)]
    public IActionResult CreateUser([FromBody] CreateUserRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Username))
            return BadRequest(new { error = "Username is required" });
        string? passwordError = PasswordPolicy.Validate(
            request.Password,
            _settingsService.Load().EffectiveSecurity
        );
        if (passwordError != null)
            return BadRequest(new { error = passwordError });

        try
        {
            HashSet<string> validPermissions = request
                .Permissions.Where(p => Permission.All.Contains(p))
                .ToHashSet();

            UserAccount account = _userService.CreateUser(
                request.Username,
                request.Password,
                validPermissions,
                request.IsAdmin,
                Actor
            );

            return Created(
                "",
                new AuthenticatedUser
                {
                    Username = account.Username,
                    IsAdmin = account.IsAdmin,
                    Permissions = account.IsAdmin ? Permission.All : account.Permissions,
                }
            );
        }
        catch (UserAuthorizationException)
        {
            return Forbid();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("{username}")]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    public IActionResult DeleteUser(string username)
    {
        string currentUser = User.Identity?.Name ?? "";
        if (string.Equals(username, currentUser, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "Cannot delete your own account" });

        try
        {
            _userService.DeleteUser(username, Actor);
            _sharingService.RemoveAllSharesForUser(username);
            return NoContent();
        }
        catch (UserAuthorizationException)
        {
            return Forbid();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPut("{username}/permissions")]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    public IActionResult UpdatePermissions(
        string username,
        [FromBody] UpdatePermissionsRequest request
    )
    {
        try
        {
            UserAccount actor = Actor;
            HashSet<string> validPermissions = request
                .Permissions.Where(p => Permission.All.Contains(p))
                .ToHashSet();

            if (request.IsAdmin.HasValue)
                _userService.UpdateAdmin(username, request.IsAdmin.Value, actor);
            _userService.UpdatePermissions(username, validPermissions, actor);
            return NoContent();
        }
        catch (UserAuthorizationException)
        {
            return Forbid();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPut("{username}/rename")]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    public IActionResult RenameUser(string username, [FromBody] RenameUserRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.NewUsername))
            return BadRequest(new { error = "New username is required" });
        UserAccount? user = _userService.GetByUsername(username);
        if (user != null && !user.IsAdmin && !EmailValidator.IsValid(request.NewUsername))
            return BadRequest(new { error = "Username must be a valid email address" });

        try
        {
            _userService.RenameUser(username, request.NewUsername, Actor);
            return NoContent();
        }
        catch (UserAuthorizationException)
        {
            return Forbid();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPut("{username}/password")]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    public IActionResult ResetPassword(string username, [FromBody] ChangePasswordRequest request)
    {
        string? passwordError = PasswordPolicy.Validate(
            request.NewPassword,
            _settingsService.Load().EffectiveSecurity
        );
        if (passwordError != null)
            return BadRequest(new { error = passwordError });

        try
        {
            _userService.ChangePassword(username, request.NewPassword, Actor);
            return NoContent();
        }
        catch (UserAuthorizationException)
        {
            return Forbid();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("{username}/send-invite")]
    [ProducesResponseType(200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> SendInviteEmail(string username)
    {
        UserAccount? user = _userService.GetByUsername(username);
        if (user == null)
            return BadRequest(new { error = "User not found" });
        if (user.IsAdmin && !User.IsInRole("Admin"))
            return Forbid();

        string? email = user.IsAdmin
            ? (string.IsNullOrWhiteSpace(user.Email) ? null : user.Email)
            : (EmailValidator.IsValid(user.Username) ? user.Username : null);

        if (string.IsNullOrWhiteSpace(email))
            return BadRequest(new { error = "User has no valid email address" });

        string tempPassword = GenerateTempPassword();
        try
        {
            UserAccount actor = Actor;
            _userService.ChangePassword(username, tempPassword, actor);
            _userService.SetMustChangePassword(username, true, actor);
        }
        catch (UserAuthorizationException)
        {
            return Forbid();
        }

        string loginUrl =
            PublicUrl.Resolve(_settingsService.Load(), $"{Request.Scheme}://{Request.Host}")
            + "/login";

        string body =
            $@"
<h2>Welcome to VmManager</h2>
<p>An account has been created for you.</p>
<p><b>Username:</b> {PublicUrl.Encode(user.Username)}<br/>
<b>Temporary Password:</b> <code>{PublicUrl.Encode(tempPassword)}</code></p>
<p><a href=""{PublicUrl.Encode(loginUrl)}"">Login here to change your password</a></p>
<p>You will be required to change your password on first login.</p>";

        await _emailService.SendAsync(email, "VmManager Invitation", body);
        return Ok(new { success = true });
    }

    private static string GenerateTempPassword()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789!@#$";
        byte[] bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
        char[] result = new char[12];
        for (int i = 0; i < 12; i++)
            result[i] = chars[bytes[i] % chars.Length];
        return new string(result);
    }

    [HttpPut("{username}/email")]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    public IActionResult UpdateEmail(string username, [FromBody] UpdateEmailRequest request)
    {
        try
        {
            _userService.UpdateEmail(username, request.Email, Actor);
            return NoContent();
        }
        catch (UserAuthorizationException)
        {
            return Forbid();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("{username}/quota")]
    [ProducesResponseType(typeof(QuotaUsage), 200)]
    public async Task<IActionResult> GetUserQuota(string username)
    {
        QuotaUsage usage = await _quotaService.GetUsageAsync(username);
        return Ok(usage);
    }

    [HttpPut("{username}/quota")]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> SetUserQuota(
        string username,
        [FromBody] SetQuotaRequest request
    )
    {
        UserAccount? user = _userService.GetByUsername(username);
        if (user == null)
            return BadRequest(new { error = "User not found" });

        int oldMax = user.MaxVms;
        _userService.UpdateMaxVms(username, request.MaxVms);

        if (oldMax != request.MaxVms)
            await _quotaService.NotifyQuotaChangedAsync(username, oldMax, request.MaxVms);

        return NoContent();
    }
}
