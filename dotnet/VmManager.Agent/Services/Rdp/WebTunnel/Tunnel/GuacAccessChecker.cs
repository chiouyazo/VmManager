using System.Security.Claims;
using VmManager.Agent.Auth;
using VmManager.Agent.Features.Tokens;

namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

public sealed class GuacAccessChecker
{
    private readonly AuthorizationService _authorization;
    private readonly UserService _users;
    private readonly ApiTokenService _tokens;

    public GuacAccessChecker(
        AuthorizationService authorization,
        UserService users,
        ApiTokenService tokens
    )
    {
        _authorization = authorization;
        _users = users;
        _tokens = tokens;
    }

    public bool IsAccountActive(ClaimsPrincipal principal)
    {
        string? tokenId = principal.FindFirst(AuthSchemes.TokenIdClaim)?.Value;
        if (tokenId != null)
            return _tokens.IsActive(tokenId);

        string username = principal.Identity?.Name ?? "";
        return !string.IsNullOrEmpty(username) && _users.GetByUsername(username) != null;
    }

    public bool CanStillConnect(ClaimsPrincipal principal, string vmName)
    {
        if (!IsAccountActive(principal))
            return false;

        if (principal.FindFirst(AuthSchemes.TokenIdClaim) != null)
            return _authorization.CanAccessVm(principal, vmName, Permission.RdpConnect);

        UserAccount? account = _users.GetByUsername(principal.Identity?.Name ?? "");
        if (account == null)
            return false;

        return _authorization.CanAccessVm(
            UserPrincipalFactory.Create(account),
            vmName,
            Permission.RdpConnect
        );
    }
}
