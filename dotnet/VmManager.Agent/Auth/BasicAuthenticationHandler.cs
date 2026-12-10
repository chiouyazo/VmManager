using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using VmManager.Agent.Services;
using VmManager.Agent.Services.Monitoring;

namespace VmManager.Agent.Auth;

public class BasicAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string ThrottledItem = "vmm.throttled";

    private readonly UserService _userService;
    private readonly LoginThrottle _throttle;
    private readonly LoginAttemptTracker _attempts;

    public BasicAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        UserService userService,
        LoginThrottle throttle,
        LoginAttemptTracker attempts
    )
        : base(options, logger, encoder)
    {
        ArgumentNullException.ThrowIfNull(userService);
        ArgumentNullException.ThrowIfNull(throttle);
        ArgumentNullException.ThrowIfNull(attempts);
        _userService = userService;
        _throttle = throttle;
        _attempts = attempts;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? authHeader = Request.Headers.Authorization.FirstOrDefault();
        if (
            authHeader == null
            || !authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)
        )
            return Task.FromResult(AuthenticateResult.NoResult());

        try
        {
            string decoded = Encoding.UTF8.GetString(
                Convert.FromBase64String(authHeader["Basic ".Length..])
            );
            int colon = decoded.IndexOf(':');
            if (colon <= 0)
                return Task.FromResult(AuthenticateResult.Fail("Invalid credentials format"));

            string username = decoded[..colon];
            string password = decoded[(colon + 1)..];

            string? address = Context.Connection.RemoteIpAddress?.ToString();
            if (_throttle.IsBlocked(username, address, out TimeSpan retryAfter))
            {
                Context.Items[ThrottledItem] = (int)Math.Ceiling(retryAfter.TotalSeconds);
                return Task.FromResult(AuthenticateResult.Fail("Too many failed attempts"));
            }

            if (!_userService.ValidateCredentials(username, password))
            {
                _throttle.RecordFailure(username, address);
                _attempts.RecordFailedAttempt(username, address);
                return Task.FromResult(AuthenticateResult.Fail("Invalid username or password"));
            }
            _throttle.RecordSuccess(username, address);

            UserAccount? account = _userService.GetByUsername(username);
            if (account == null)
                return Task.FromResult(AuthenticateResult.Fail("User not found"));

            List<Claim> claims = [new Claim(ClaimTypes.Name, account.Username)];

            if (account.MustChangePassword)
                claims.Add(new Claim(AuthSchemes.MustChangePasswordClaim, "true"));

            if (account.IsAdmin)
            {
                claims.Add(new Claim(ClaimTypes.Role, "Admin"));
                foreach (string permission in Permission.All)
                    claims.Add(new Claim(Permission.PermissionClaimType, permission));
            }
            else
            {
                foreach (string permission in account.Permissions)
                    claims.Add(new Claim(Permission.PermissionClaimType, permission));
            }

            ClaimsIdentity identity = new(claims, Scheme.Name);
            ClaimsPrincipal principal = new(identity);
            AuthenticationTicket ticket = new(principal, Scheme.Name);

            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Basic authentication failed");
            return Task.FromResult(AuthenticateResult.Fail("Invalid authorization header"));
        }
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Context.Items.TryGetValue(ThrottledItem, out object? seconds) && seconds is int retry)
        {
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            Response.Headers.RetryAfter = retry.ToString();
            return Task.CompletedTask;
        }

        Response.StatusCode = 401;
        Response.Headers.WWWAuthenticate = "Basic realm=\"VmManager\"";
        return Task.CompletedTask;
    }
}
