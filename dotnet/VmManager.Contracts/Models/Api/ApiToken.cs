using System.Text.Json.Serialization;

namespace VmManager.Contracts.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ApiTokenKind
{
    Personal,
    Service,
}

/// <summary>Metadata of an API token. The secret itself is never returned after creation.</summary>
public sealed class ApiTokenInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ApiTokenKind Kind { get; set; }

    /// <summary>User name for personal tokens, <c>svc:name</c> identity for service tokens.</summary>
    public string Owner { get; set; } = "";

    public string CreatedBy { get; set; } = "";
    public List<string> Scopes { get; set; } = [];

    /// <summary>Service tokens only: may set the owner of resources and act on any owner's resources.</summary>
    public bool CanSetOwner { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public bool IsActive { get; set; }
}

public sealed class CreateApiTokenRequest
{
    public string Name { get; set; } = "";
    public ApiTokenKind Kind { get; set; } = ApiTokenKind.Personal;

    /// <summary>Permission strings. Empty on a personal token means all permissions of the user.</summary>
    public List<string> Scopes { get; set; } = [];

    public int? ExpiresInDays { get; set; }
    public bool CanSetOwner { get; set; }
}

public sealed class CreateApiTokenResponse
{
    /// <summary>The bearer secret. Shown exactly once.</summary>
    public string Token { get; set; } = "";

    public ApiTokenInfo Info { get; set; } = new ApiTokenInfo();
}
