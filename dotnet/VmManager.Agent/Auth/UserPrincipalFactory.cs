using System.Security.Claims;
using VmManager.Agent.Services;
using VmManager.Contracts.Models;

namespace VmManager.Agent.Auth;

public static class UserPrincipalFactory
{
    public static ClaimsPrincipal Create(UserAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);

        List<Claim> claims = new List<Claim>
        {
            new Claim(ClaimTypes.Name, account.Username),
            new Claim(ClaimTypes.Email, account.Email),
            new Claim(AuthSchemes.PasswordStampClaim, account.PasswordStamp),
        };

        if (account.MustChangePassword)
            claims.Add(new Claim(AuthSchemes.MustChangePasswordClaim, "true"));

        IEnumerable<string> permissions = account.Permissions;
        if (account.IsAdmin)
        {
            claims.Add(new Claim(ClaimTypes.Role, "Admin"));
            permissions = Permission.All;
        }

        foreach (string permission in permissions)
            claims.Add(new Claim(Permission.PermissionClaimType, permission));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, AuthSchemes.Cookie));
    }
}
