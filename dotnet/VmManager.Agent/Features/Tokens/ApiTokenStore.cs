using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VmManager.Agent.Features.Tokens;

public sealed class ApiTokenRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ApiTokenKind Kind { get; set; }
    public string Owner { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public string OwnerStamp { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public string Hash { get; set; } = "";
    public List<string> Scopes { get; set; } = [];
    public bool CanSetOwner { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }

    public bool IsActive(DateTime nowUtc) =>
        RevokedAt == null && (ExpiresAt == null || ExpiresAt > nowUtc);
}

/// <summary>
/// Persists API tokens. Only a SHA-256 hash of the secret is stored; the plaintext token
/// has the form <c>vmm_{id}_{secret}</c> and is returned once at creation.
/// </summary>
public sealed class ApiTokenStore
{
    public const string TokenPrefix = "vmm_";
    private static readonly TimeSpan LastUsedPersistInterval = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly ILogger<ApiTokenStore> _logger;
    private readonly TimeProvider _time;
    private readonly object _lock = new object();
    private readonly List<ApiTokenRecord> _records;
    private DateTime _lastPersistedUtc = DateTime.MinValue;
    private bool _dirty;

    public ApiTokenStore(IAppPaths paths, ILogger<ApiTokenStore> logger, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(time);
        _path = Path.Combine(paths.AppDataDir, "api-tokens.json");
        _logger = logger;
        _time = time;
        _records = Load();
    }

    public List<ApiTokenRecord> GetAll()
    {
        lock (_lock)
        {
            return [.. _records];
        }
    }

    public ApiTokenRecord? Get(string id)
    {
        lock (_lock)
        {
            return _records.Find(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        }
    }

    public (string Token, ApiTokenRecord Record) Create(
        string name,
        ApiTokenKind kind,
        string owner,
        string createdBy,
        IEnumerable<string> scopes,
        bool canSetOwner,
        DateTime? expiresAtUtc,
        string ownerId = "",
        string ownerStamp = ""
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentNullException.ThrowIfNull(scopes);

        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();
        string secret = Base64Url(RandomNumberGenerator.GetBytes(32));
        ApiTokenRecord record = new ApiTokenRecord
        {
            Id = id,
            Name = name.Trim(),
            Kind = kind,
            Owner = owner,
            OwnerId = ownerId,
            OwnerStamp = ownerStamp,
            CreatedBy = createdBy,
            Hash = HashSecret(secret),
            Scopes = scopes.Distinct(StringComparer.Ordinal).ToList(),
            CanSetOwner = canSetOwner,
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            ExpiresAt = expiresAtUtc,
        };

        lock (_lock)
        {
            _records.Add(record);
            Persist();
        }
        _logger.LogInformation(
            "Created {Kind} API token {TokenId} '{Name}' for {Owner}",
            kind,
            id,
            record.Name,
            owner
        );
        return ($"{TokenPrefix}{id}_{secret}", record);
    }

    public ApiTokenRecord? Validate(string token)
    {
        if (!TryParse(token, out string id, out string secret))
            return null;

        lock (_lock)
        {
            ApiTokenRecord? record = _records.Find(r => string.Equals(r.Id, id));
            if (record == null)
                return null;

            byte[] expected = Encoding.ASCII.GetBytes(record.Hash);
            byte[] actual = Encoding.ASCII.GetBytes(HashSecret(secret));
            if (!CryptographicOperations.FixedTimeEquals(expected, actual))
                return null;

            DateTime now = _time.GetUtcNow().UtcDateTime;
            if (!record.IsActive(now))
                return null;

            record.LastUsedAt = now;
            _dirty = true;
            if (now - _lastPersistedUtc > LastUsedPersistInterval)
                Persist();
            return record;
        }
    }

    public bool Revoke(string id)
    {
        lock (_lock)
        {
            ApiTokenRecord? record = _records.Find(r => string.Equals(r.Id, id));
            if (record == null)
                return false;
            record.RevokedAt ??= _time.GetUtcNow().UtcDateTime;
            Persist();
            _logger.LogInformation("Revoked API token {TokenId}", id);
            return true;
        }
    }

    public int RevokePersonalForOwner(string owner)
    {
        int revoked = 0;
        lock (_lock)
        {
            DateTime now = _time.GetUtcNow().UtcDateTime;
            foreach (
                ApiTokenRecord record in _records.Where(r =>
                    r.Kind == ApiTokenKind.Personal
                    && r.RevokedAt == null
                    && string.Equals(r.Owner, owner, StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                record.RevokedAt = now;
                revoked++;
            }
            if (revoked > 0)
                Persist();
        }
        if (revoked > 0)
            _logger.LogInformation("Revoked {Count} personal tokens of {Owner}", revoked, owner);
        return revoked;
    }

    public void BindOwner(string id, string ownerId, string ownerStamp)
    {
        lock (_lock)
        {
            ApiTokenRecord? record = _records.Find(r => string.Equals(r.Id, id));
            if (record == null || !string.IsNullOrEmpty(record.OwnerId))
                return;
            record.OwnerId = ownerId;
            record.OwnerStamp = ownerStamp;
            Persist();
        }
    }

    public void Flush()
    {
        lock (_lock)
        {
            if (_dirty)
                Persist();
        }
    }

    public static ApiTokenInfo ToInfo(ApiTokenRecord record, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(record);
        return new ApiTokenInfo
        {
            Id = record.Id,
            Name = record.Name,
            Kind = record.Kind,
            Owner = record.Owner,
            CreatedBy = record.CreatedBy,
            Scopes = [.. record.Scopes],
            CanSetOwner = record.CanSetOwner,
            CreatedAt = record.CreatedAt,
            ExpiresAt = record.ExpiresAt,
            LastUsedAt = record.LastUsedAt,
            RevokedAt = record.RevokedAt,
            IsActive = record.IsActive(nowUtc),
        };
    }

    private static bool TryParse(string token, out string id, out string secret)
    {
        id = "";
        secret = "";
        if (string.IsNullOrEmpty(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal))
            return false;

        string rest = token[TokenPrefix.Length..];
        int sep = rest.IndexOf('_');
        if (sep <= 0 || sep == rest.Length - 1)
            return false;

        id = rest[..sep];
        secret = rest[(sep + 1)..];
        return true;
    }

    private static string HashSecret(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private List<ApiTokenRecord> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                string json = File.ReadAllText(_path);
                return JsonSerializer.Deserialize<List<ApiTokenRecord>>(json) ?? [];
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load API tokens from {Path}", _path);
        }
        return [];
    }

    private void Persist()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string json = JsonSerializer.Serialize(_records, WriteOptions);
            string tempPath = _path + ".tmp";
            File.WriteAllText(tempPath, json);
            AtomicFile.Replace(tempPath, _path);
            _dirty = false;
            _lastPersistedUtc = _time.GetUtcNow().UtcDateTime;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save API tokens to {Path}", _path);
        }
    }
}
