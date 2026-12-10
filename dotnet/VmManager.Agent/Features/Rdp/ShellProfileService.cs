using System.Security.Claims;
using System.Text.RegularExpressions;

namespace VmManager.Agent.Features.Rdp;

public sealed class ShellProfileException : Exception
{
    public ShellProfileException(string message)
        : base(message) { }
}

public sealed partial class ShellProfileService
{
    private readonly ShellProfileStore _store;
    private readonly AuthorizationService _authorization;

    public ShellProfileService(ShellProfileStore store, AuthorizationService authorization)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(authorization);
        _store = store;
        _authorization = authorization;
    }

    public List<ShellProfile> GetAll() =>
        _store.GetAll().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public ShellProfile? Get(string id) => _store.Get(id);

    /// <summary>Profiles the user may use, optionally narrowed to those matching a VM's labels.</summary>
    public List<ShellProfile> ListFor(
        ClaimsPrincipal user,
        IReadOnlyDictionary<string, string>? vmLabels
    )
    {
        ArgumentNullException.ThrowIfNull(user);
        return GetAll()
            .Where(p =>
                p.Enabled && IsAllowed(p, user) && (vmLabels == null || MatchesLabels(p, vmLabels))
            )
            .ToList();
    }

    public bool IsAllowed(ShellProfile profile, ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(user);

        if (user.IsInRole("Admin") || _authorization.IsTrustedService(user))
            return true;
        if (profile.AllowedRoles.Count == 0 && profile.AllowedUsers.Count == 0)
            return profile.Everyone;
        if (profile.Everyone)
            return true;

        string name = user.Identity?.Name ?? "";
        if (
            profile.AllowedUsers.Any(u =>
                string.Equals(u, name, StringComparison.OrdinalIgnoreCase)
            )
        )
            return true;

        foreach (string role in profile.AllowedRoles)
        {
            if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase))
                continue;
            if (user.HasClaim(Permission.PermissionClaimType, role))
                return true;
        }
        return false;
    }

    public static bool MatchesLabels(
        ShellProfile profile,
        IReadOnlyDictionary<string, string> labels
    )
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(labels);

        KeyValuePair<string, string> reference = labels.FirstOrDefault(kv =>
            string.Equals(kv.Key, VmLabels.Profiles, StringComparison.OrdinalIgnoreCase)
        );
        if (
            reference.Key != null
            && !string.IsNullOrWhiteSpace(reference.Value)
            && !reference
                .Value.Split(
                    ',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                )
                .Contains(profile.Id, StringComparer.OrdinalIgnoreCase)
        )
            return false;

        foreach ((string key, string value) in profile.RequiredLabels)
        {
            KeyValuePair<string, string> found = labels.FirstOrDefault(kv =>
                string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)
            );
            if (found.Key == null)
                return false;
            if (
                !string.IsNullOrEmpty(value)
                && !string.Equals(found.Value, value, StringComparison.Ordinal)
            )
                return false;
        }
        return true;
    }

    public ShellProfile Save(ShellProfile profile, bool create)
    {
        ArgumentNullException.ThrowIfNull(profile);

        profile.Name = (profile.Name ?? "").Trim();
        if (profile.Name.Length is 0 or > 100)
            throw new ShellProfileException("Profile name must be 1 to 100 characters.");

        if (string.IsNullOrWhiteSpace(profile.Id))
            profile.Id = Slugify(profile.Name);
        profile.Id = profile.Id.Trim().ToLowerInvariant();
        if (!IdPattern().IsMatch(profile.Id))
            throw new ShellProfileException(
                "Profile id may only contain a-z, 0-9, '-', '_' and '.' (1 to 48 characters)."
            );

        if (profile.Mode != RdpMode.Desktop && string.IsNullOrWhiteSpace(profile.Program))
            throw new ShellProfileException($"A {profile.Mode} profile needs a program.");

        string[] fields =
        [
            profile.Name,
            profile.Description,
            profile.Program,
            profile.Arguments,
            profile.WorkingDirectory,
        ];
        if (fields.Any(value => (value ?? "").Any(char.IsControl)))
            throw new ShellProfileException("Profile fields may not contain control characters.");

        profile.Program = profile.Program?.Trim() ?? "";
        profile.Arguments = profile.Arguments?.Trim() ?? "";
        profile.WorkingDirectory = profile.WorkingDirectory?.Trim() ?? "";
        profile.AllowedRoles =
        [
            .. profile
                .AllowedRoles.Select(r => r.Trim())
                .Where(r => r.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
        profile.AllowedUsers =
        [
            .. profile
                .AllowedUsers.Select(r => r.Trim())
                .Where(r => r.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
        profile.RequiredLabels = new Dictionary<string, string>(
            profile.RequiredLabels ?? [],
            StringComparer.OrdinalIgnoreCase
        );

        bool exists = _store.Get(profile.Id) != null;
        if (create && exists)
            throw new ShellProfileException($"A profile with id '{profile.Id}' already exists.");

        _store.Upsert(profile);
        return profile;
    }

    public bool Delete(string id) => _store.Remove(id);

    private static string Slugify(string name)
    {
        string slug = SlugPattern().Replace(name.ToLowerInvariant(), "-").Trim('-');
        return slug.Length > 48 ? slug[..48].Trim('-') : slug;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,47}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugPattern();
}
