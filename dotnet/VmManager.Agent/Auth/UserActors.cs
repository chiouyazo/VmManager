using System.Security.Claims;
using VmManager.Agent.Services;
using VmManager.Contracts.Models;

namespace VmManager.Agent.Auth;

public static class UserActors
{
    public static UserAccount FromPrincipal(UserService users, ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(principal);

        string name = principal.Identity?.Name ?? "";
        UserAccount? stored = name.Length == 0 ? null : users.GetByUsername(name);
        return new UserAccount
        {
            Id = stored?.Id ?? "",
            Username = name,
            IsAdmin = principal.IsInRole("Admin"),
            Permissions =
            [
                .. principal.FindAll(Permission.PermissionClaimType).Select(c => c.Value),
            ],
        };
    }
}
