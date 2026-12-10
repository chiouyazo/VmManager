using System.Security.Claims;

namespace VmManager.Agent.Features.Tokens;

public sealed class TokenValidationException : Exception
{
    public TokenValidationException(string message)
        : base(message) { }
}

public sealed class ApiTokenService
{
    public const int DefaultPersonalLifetimeDays = 90;
    public const int MaxPersonalLifetimeDays = 365;
    public const string ServiceIdentityPrefix = "svc:";

    private readonly ApiTokenStore _store;
    private readonly UserService _users;
    private readonly TimeProvider _time;

    public ApiTokenService(ApiTokenStore store, UserService users, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _users = users;
        _time = time;
        _users.UserChanged += (username, _) => _store.RevokePersonalForOwner(username);
    }

    public CreateApiTokenResponse Create(CreateApiTokenRequest request, ClaimsPrincipal creator)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(creator);

        string name = (request.Name ?? "").Trim();
        if (name.Length is 0 or > 80)
            throw new TokenValidationException("Token name must be 1 to 80 characters.");

        string creatorName = creator.Identity?.Name ?? "";
        HashSet<string> creatorPermissions = creator.IsInRole("Admin")
            ? [.. Permission.All]
            : creator
                .Claims.Where(c => c.Type == Permission.PermissionClaimType)
                .Select(c => c.Value)
                .ToHashSet(StringComparer.Ordinal);

        List<string> scopes = (request.Scopes ?? []).Select(s => s.Trim()).Distinct().ToList();
        foreach (string scope in scopes)
        {
            if (!Permission.All.Contains(scope))
                throw new TokenValidationException($"Unknown scope '{scope}'.");
            if (!creatorPermissions.Contains(scope))
                throw new TokenValidationException(
                    $"You cannot grant scope '{scope}' because you do not hold it."
                );
        }

        DateTime now = _time.GetUtcNow().UtcDateTime;
        string owner;
        DateTime? expiresAt;
        bool canSetOwner = false;

        if (request.Kind == ApiTokenKind.Service)
        {
            if (!creatorPermissions.Contains(Permission.UsersManage))
                throw new TokenValidationException(
                    "Creating service tokens requires the users.manage permission."
                );
            if (scopes.Count == 0)
                throw new TokenValidationException("Service tokens need at least one scope.");

            owner = ServiceIdentityPrefix + SanitizeServiceName(name);
            canSetOwner = request.CanSetOwner;
            expiresAt = request.ExpiresInDays is > 0
                ? now.AddDays(request.ExpiresInDays.Value)
                : null;
        }
        else
        {
            if (string.IsNullOrEmpty(creatorName))
                throw new TokenValidationException("Personal tokens need an interactive user.");
            if (request.CanSetOwner)
                throw new TokenValidationException("Only service tokens can have CanSetOwner.");

            owner = creatorName;
            int days = request.ExpiresInDays is > 0
                ? Math.Min(request.ExpiresInDays.Value, MaxPersonalLifetimeDays)
                : DefaultPersonalLifetimeDays;
            expiresAt = now.AddDays(days);
        }

        UserAccount? ownerAccount =
            request.Kind == ApiTokenKind.Personal ? _users.GetByUsername(owner) : null;
        (string token, ApiTokenRecord record) = _store.Create(
            name,
            request.Kind,
            owner,
            creatorName,
            scopes,
            canSetOwner,
            expiresAt,
            ownerAccount?.Id ?? "",
            ownerAccount?.PasswordStamp ?? ""
        );
        return new CreateApiTokenResponse
        {
            Token = token,
            Info = ApiTokenStore.ToInfo(record, now),
        };
    }

    public List<ApiTokenInfo> List(ClaimsPrincipal caller, bool all)
    {
        ArgumentNullException.ThrowIfNull(caller);
        DateTime now = _time.GetUtcNow().UtcDateTime;
        string name = caller.Identity?.Name ?? "";
        bool canSeeAll = all && IsTokenAdmin(caller);

        return _store
            .GetAll()
            .Where(r =>
                canSeeAll || string.Equals(r.Owner, name, StringComparison.OrdinalIgnoreCase)
            )
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => ApiTokenStore.ToInfo(r, now))
            .ToList();
    }

    public ApiTokenInfo? Get(string id, ClaimsPrincipal caller)
    {
        ApiTokenRecord? record = _store.Get(id);
        if (record == null || !CanManage(record, caller))
            return null;
        return ApiTokenStore.ToInfo(record, _time.GetUtcNow().UtcDateTime);
    }

    public bool IsActive(string id)
    {
        ApiTokenRecord? record = _store.Get(id);
        return record != null && record.IsActive(_time.GetUtcNow().UtcDateTime);
    }

    public bool Revoke(string id, ClaimsPrincipal caller)
    {
        ApiTokenRecord? record = _store.Get(id);
        if (record == null || !CanManage(record, caller))
            return false;
        return _store.Revoke(id);
    }

    public ClaimsPrincipal? Authenticate(string token)
    {
        ApiTokenRecord? record = _store.Validate(token);
        if (record == null)
            return null;

        List<Claim> claims = [new Claim(AuthSchemes.TokenIdClaim, record.Id)];
        HashSet<string> permissions;
        bool isAdmin = false;

        if (record.Kind == ApiTokenKind.Service)
        {
            claims.Add(new Claim(ClaimTypes.Name, record.Owner));
            permissions = [.. record.Scopes.Where(Permission.All.Contains)];
            if (record.CanSetOwner)
                claims.Add(new Claim(AuthSchemes.CanSetOwnerClaim, "true"));
        }
        else
        {
            UserAccount? user = string.IsNullOrEmpty(record.OwnerId)
                ? _users.GetByUsername(record.Owner)
                : _users.GetById(record.OwnerId);
            if (
                user == null
                || !string.Equals(user.Username, record.Owner, StringComparison.OrdinalIgnoreCase)
            )
                return null;
            if (string.IsNullOrEmpty(record.OwnerId))
                _store.BindOwner(record.Id, user.Id, user.PasswordStamp);
            else if (
                !string.IsNullOrEmpty(record.OwnerStamp)
                && !string.Equals(record.OwnerStamp, user.PasswordStamp, StringComparison.Ordinal)
            )
                return null;

            if (user.MustChangePassword)
                claims.Add(new Claim(AuthSchemes.MustChangePasswordClaim, "true"));
            claims.Add(new Claim(ClaimTypes.Name, user.Username));
            if (!string.IsNullOrEmpty(user.Email))
                claims.Add(new Claim(ClaimTypes.Email, user.Email));

            HashSet<string> userPermissions = user.IsAdmin ? [.. Permission.All] : user.Permissions;
            if (record.Scopes.Count == 0)
            {
                permissions = [.. userPermissions];
                isAdmin = user.IsAdmin;
            }
            else
            {
                permissions = [.. record.Scopes.Where(userPermissions.Contains)];
            }
        }

        if (isAdmin)
            claims.Add(new Claim(ClaimTypes.Role, "Admin"));
        foreach (string permission in permissions)
            claims.Add(new Claim(Permission.PermissionClaimType, permission));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, AuthSchemes.Bearer));
    }

    private static bool IsTokenAdmin(ClaimsPrincipal caller) =>
        caller.IsInRole("Admin")
        || caller.HasClaim(Permission.PermissionClaimType, Permission.UsersManage);

    private static bool CanManage(ApiTokenRecord record, ClaimsPrincipal caller)
    {
        if (IsTokenAdmin(caller))
            return true;
        return string.Equals(
            record.Owner,
            caller.Identity?.Name,
            StringComparison.OrdinalIgnoreCase
        );
    }

    private static string SanitizeServiceName(string name)
    {
        char[] chars = name.ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-')
            .ToArray();
        string sanitized = new string(chars).Trim('-');
        return sanitized.Length == 0 ? "service" : sanitized;
    }
}
