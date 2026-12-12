using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using VmManager.Agent.Auth;
using VmManager.Agent.Services;

namespace VmManager.Agent.Components.Auth;

public sealed class BasicAuthStateProvider : RevalidatingServerAuthenticationStateProvider
{
    private static readonly string[] ComparedClaimTypes =
    [
        AuthSchemes.PasswordStampClaim,
        AuthSchemes.MustChangePasswordClaim,
        ClaimTypes.Role,
        Permission.PermissionClaimType,
    ];

    private readonly UserService _users;
    private ClaimsPrincipal _currentUser = new ClaimsPrincipal(new ClaimsIdentity());

    public BasicAuthStateProvider(ILoggerFactory loggerFactory, UserService users)
        : base(loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(users);
        _users = users;
        AuthenticationStateChanged += task => _ = CaptureUserAsync(task);
    }

    protected override TimeSpan RevalidationInterval => TimeSpan.FromSeconds(30);

    public ClaimsPrincipal CurrentPrincipal => _currentUser;
    public string CurrentUsername => _currentUser.Identity?.Name ?? "";
    public string CurrentEmail => _currentUser.FindFirst(ClaimTypes.Email)?.Value ?? "";
    public bool MustChangePassword =>
        _currentUser.HasClaim(AuthSchemes.MustChangePasswordClaim, "true");

    protected override Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState,
        CancellationToken cancellationToken
    )
    {
        ClaimsPrincipal principal = authenticationState.User;
        if (principal.Identity?.IsAuthenticated != true)
            return Task.FromResult(true);

        UserAccount? account = _users.GetByUsername(principal.Identity.Name ?? "");
        if (account == null)
            return Task.FromResult(false);

        return Task.FromResult(
            ClaimSet(principal).SetEquals(ClaimSet(UserPrincipalFactory.Create(account)))
        );
    }

    private static HashSet<string> ClaimSet(ClaimsPrincipal principal) =>
        [
            .. principal
                .Claims.Where(c => ComparedClaimTypes.Contains(c.Type))
                .Select(c => c.Type + "|" + c.Value),
        ];

    private async Task CaptureUserAsync(Task<AuthenticationState> authenticationStateTask)
    {
        AuthenticationState state = await authenticationStateTask;
        _currentUser = state.User;
    }
}
