using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VmManager.Agent.Services.Rdp.Crypto;

namespace VmManager.Agent.Services;

public class UserService
{
    private readonly string _usersPath;
    private readonly string _credentialsPath;
    private readonly ILogger<UserService> _logger;
    private static readonly object FileLock = new object();
    private static readonly TimeSpan AuthCacheLifetime = TimeSpan.FromSeconds(60);
    private static readonly string DummySalt = GenerateSalt();

    private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
    };

    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        string,
        DateTime
    > _authCache = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>();
    private List<UserAccount>? _cache;
    private DateTime _cacheWriteTimeUtc;
    private long _cacheLength;

    public event Action<string, UserChangeKind>? UserChanged;

    private readonly SecretProtector? _protector;

    public UserService(
        IAppPaths paths,
        ILogger<UserService> logger,
        SecretProtector? protector = null
    )
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _protector = protector;
        _usersPath = paths.UsersPath;
        _credentialsPath = Path.Combine(paths.AppDataDir, "api-credentials.txt");
        _logger = logger;
        EnsureAdminExists();
        RemoveStaleCredentialsFile();
    }

    public List<UserAccount> GetAll()
    {
        lock (FileLock)
        {
            return [.. LoadUsers().Select(Clone)];
        }
    }

    public UserAccount? GetByUsername(string username)
    {
        lock (FileLock)
        {
            UserAccount? user = FindUser(LoadUsers(), username);
            return user == null ? null : Clone(user);
        }
    }

    public string? GetPrimaryAdminUsername()
    {
        lock (FileLock)
        {
            return LoadUsers()
                .Where(u => u.IsAdmin)
                .OrderBy(u => u.CreatedAt)
                .Select(u => u.Username)
                .FirstOrDefault();
        }
    }

    public UserAccount? GetById(string id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        lock (FileLock)
        {
            UserAccount? user = LoadUsers()
                .FirstOrDefault(u => string.Equals(u.Id, id, StringComparison.Ordinal));
            return user == null ? null : Clone(user);
        }
    }

    private static UserAccount Clone(UserAccount user) =>
        JsonSerializer.Deserialize<UserAccount>(JsonSerializer.Serialize(user))!;

    private static UserAccount? FindUser(List<UserAccount> users, string identifier)
    {
        return users.FirstOrDefault(u =>
            string.Equals(u.Username, identifier, StringComparison.OrdinalIgnoreCase)
            || (
                !string.IsNullOrEmpty(u.DisplayUsername)
                && string.Equals(u.DisplayUsername, identifier, StringComparison.OrdinalIgnoreCase)
            )
        );
    }

    private static UserAccount? ResolveActor(List<UserAccount> users, UserAccount? actor)
    {
        if (actor == null)
            return null;
        bool isAdmin = actor.IsAdmin;
        HashSet<string> permissions = isAdmin ? [.. Permission.All] : [.. actor.Permissions];
        if (!string.IsNullOrEmpty(actor.Id))
        {
            UserAccount? stored = users.FirstOrDefault(u =>
                string.Equals(u.Id, actor.Id, StringComparison.Ordinal)
            );
            if (stored == null)
                throw new UserAuthorizationException("The acting user no longer exists");
            isAdmin &= stored.IsAdmin;
            permissions.IntersectWith(stored.IsAdmin ? Permission.All : stored.Permissions);
        }
        if (!isAdmin && !permissions.Contains(Permission.UsersManage))
            throw new UserAuthorizationException("Not allowed to manage users");
        return new UserAccount
        {
            Id = actor.Id,
            Username = actor.Username,
            IsAdmin = isAdmin,
            Permissions = permissions,
        };
    }

    private static UserAccount? AuthorizeTarget(
        List<UserAccount> users,
        UserAccount? actor,
        UserAccount target
    )
    {
        UserAccount? current = ResolveActor(users, actor);
        if (current != null && target.IsAdmin && !current.IsAdmin)
            throw new UserAuthorizationException(
                "Only administrators may modify administrator accounts"
            );
        return current;
    }

    private static void RequireGrantable(UserAccount? current, IEnumerable<string> permissions)
    {
        if (current == null || current.IsAdmin)
            return;
        string? missing = permissions.FirstOrDefault(p => !current.Permissions.Contains(p));
        if (missing != null)
            throw new UserAuthorizationException(
                "Cannot grant a permission you do not hold: " + missing
            );
    }

    public UserAccount CreateUser(
        string username,
        string password,
        HashSet<string> permissions,
        bool isAdmin,
        UserAccount? actor = null
    )
    {
        if (!isAdmin && !EmailValidator.IsValid(username))
            throw new InvalidOperationException(
                "Username must be a valid email address: " + username
            );

        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? current = ResolveActor(users, actor);
            if (current != null && isAdmin && !current.IsAdmin)
                throw new UserAuthorizationException(
                    "Only administrators may create administrator accounts"
                );
            RequireGrantable(current, permissions);
            CheckIdentifierAvailable(users, username, null);

            string salt = GenerateSalt();
            UserAccount account = new UserAccount
            {
                Id = Guid.NewGuid().ToString("N"),
                PasswordStamp = Guid.NewGuid().ToString("N"),
                Username = username,
                Email = EmailValidator.IsValid(username) ? username : "",
                PasswordHash = HashPassword(password, salt),
                Salt = salt,
                IsAdmin = isAdmin,
                Permissions = permissions,
                CreatedAt = DateTime.UtcNow,
                MustChangePassword = !isAdmin,
                NtHash = ComputeNtHashHex(password),
            };

            users.Add(account);
            SaveUsers(users);
            _logger.LogInformation("Created user {Username} (admin={IsAdmin})", username, isAdmin);
            return Clone(account);
        }
    }

    public void DeleteUser(string username, UserAccount? actor = null)
    {
        string removedName;
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? target = users.FirstOrDefault(u =>
                string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)
            );
            if (target == null)
                throw new InvalidOperationException("User not found: " + username);
            UserAccount? current = AuthorizeTarget(users, actor, target);
            if (current != null && string.Equals(current.Id, target.Id, StringComparison.Ordinal))
                throw new UserAuthorizationException("Cannot delete your own account");
            removedName = target.Username;
            users.Remove(target);
            SaveUsers(users);
            _logger.LogInformation("Deleted user {Username}", username);
        }
        UserChanged?.Invoke(removedName, UserChangeKind.Deleted);
    }

    public void UpdatePermissions(
        string username,
        HashSet<string> permissions,
        UserAccount? actor = null
    )
    {
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = users.FirstOrDefault(u =>
                string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)
            );
            if (user == null)
                throw new InvalidOperationException("User not found: " + username);
            UserAccount? current = AuthorizeTarget(users, actor, user);
            RequireGrantable(current, permissions.Where(p => !user.Permissions.Contains(p)));
            user.Permissions = permissions;
            SaveUsers(users);
        }
    }

    public void UpdateAdmin(string username, bool isAdmin, UserAccount? actor = null)
    {
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = users.FirstOrDefault(u =>
                string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)
            );
            if (user == null)
                throw new InvalidOperationException("User not found: " + username);
            UserAccount? current = AuthorizeTarget(users, actor, user);
            if (current != null && !current.IsAdmin && user.IsAdmin != isAdmin)
                throw new UserAuthorizationException(
                    "Only administrators may change the administrator flag"
                );
            user.IsAdmin = isAdmin;
            SaveUsers(users);
        }
    }

    public void SetMustChangePassword(string username, bool mustChange, UserAccount? actor = null)
    {
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = users.FirstOrDefault(u =>
                string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)
            );
            if (user == null)
                throw new InvalidOperationException("User not found: " + username);
            AuthorizeTarget(users, actor, user);
            user.MustChangePassword = mustChange;
            SaveUsers(users);
        }
    }

    public void UpdateEmail(string username, string email, UserAccount? actor = null)
    {
        if (!string.IsNullOrWhiteSpace(email) && !EmailValidator.IsValid(email))
            throw new InvalidOperationException("Invalid email address: " + email);

        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = FindUser(users, username);
            if (user == null)
                throw new InvalidOperationException("User not found: " + username);
            AuthorizeTarget(users, actor, user);
            if (!string.IsNullOrWhiteSpace(email))
                CheckIdentifierAvailable(users, email, username);
            user.Email = email;
            SaveUsers(users);
        }
    }

    public void UpdateDisplayUsername(
        string username,
        string displayUsername,
        UserAccount? actor = null
    )
    {
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = FindUser(users, username);
            if (user == null)
                throw new InvalidOperationException("User not found: " + username);
            AuthorizeTarget(users, actor, user);
            if (!string.IsNullOrWhiteSpace(displayUsername))
                CheckIdentifierAvailable(users, displayUsername, username);
            user.DisplayUsername = displayUsername.Trim();
            SaveUsers(users);
        }
    }

    private static void CheckIdentifierAvailable(
        List<UserAccount> users,
        string identifier,
        string? excludeUsername
    )
    {
        UserAccount? conflict = users.FirstOrDefault(u =>
            (
                excludeUsername == null
                || !string.Equals(u.Username, excludeUsername, StringComparison.OrdinalIgnoreCase)
            )
            && (
                string.Equals(u.Username, identifier, StringComparison.OrdinalIgnoreCase)
                || string.Equals(u.Email, identifier, StringComparison.OrdinalIgnoreCase)
                || string.Equals(u.DisplayUsername, identifier, StringComparison.OrdinalIgnoreCase)
            )
        );
        if (conflict != null)
            throw new InvalidOperationException("Already taken by another user: " + identifier);
    }

    public void UpdateVmCredentials(string username, string vmUsername, string vmPassword)
    {
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = FindUser(users, username);
            if (user == null)
                throw new InvalidOperationException("User not found: " + username);
            user.VmUsername = vmUsername;
            user.VmPassword = vmPassword;
            SaveUsers(users);
        }
    }

    public void UpdateMaxVms(string username, int maxVms)
    {
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = users.FirstOrDefault(u =>
                string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)
            );
            if (user == null)
                throw new InvalidOperationException("User not found: " + username);
            user.MaxVms = maxVms;
            SaveUsers(users);
        }
    }

    public bool ValidateCredentials(string username, string password)
    {
        string salt;
        string expectedHash;
        string knownUsername;
        bool needsNtHash;
        lock (FileLock)
        {
            UserAccount? user = FindUser(LoadUsers(), username);
            if (user == null)
            {
                _ = HashPassword(password, DummySalt);
                _logger.LogWarning("Login failed: unknown user");
                return false;
            }
            salt = user.Salt;
            expectedHash = user.PasswordHash;
            knownUsername = user.Username;
            needsNtHash = string.IsNullOrEmpty(user.NtHash);
        }

        string cacheKey = AuthCacheKey(knownUsername, password, expectedHash);
        DateTime now = DateTime.UtcNow;
        if (!needsNtHash && _authCache.TryGetValue(cacheKey, out DateTime until) && until > now)
            return true;

        string hash = HashPassword(password, salt);
        bool valid = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(hash),
            Encoding.UTF8.GetBytes(expectedHash)
        );
        if (!valid)
            return false;

        if (needsNtHash)
        {
            lock (FileLock)
            {
                UserAccount? user = FindUser(LoadUsers(), knownUsername);
                if (user != null && string.IsNullOrEmpty(user.NtHash))
                {
                    user.NtHash = ComputeNtHashHex(password);
                    SaveUsers(LoadUsers());
                }
            }
        }

        if (_authCache.Count > 1024)
        {
            foreach (KeyValuePair<string, DateTime> entry in _authCache)
            {
                if (entry.Value <= now)
                    _authCache.TryRemove(entry.Key, out _);
            }
        }
        _authCache[cacheKey] = now + AuthCacheLifetime;
        return true;
    }

    private static string AuthCacheKey(string username, string password, string passwordHash) =>
        Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    username.ToLowerInvariant() + "\0" + password + "\0" + passwordHash
                )
            )
        );

    public void RenameUser(string oldUsername, string newUsername, UserAccount? actor = null)
    {
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = users.FirstOrDefault(u =>
                string.Equals(u.Username, oldUsername, StringComparison.OrdinalIgnoreCase)
            );
            if (user == null)
                throw new InvalidOperationException("User not found: " + oldUsername);
            AuthorizeTarget(users, actor, user);
            if (
                users.Any(u =>
                    string.Equals(u.Username, newUsername, StringComparison.OrdinalIgnoreCase)
                )
            )
                throw new InvalidOperationException("Username already taken: " + newUsername);
            oldUsername = user.Username;
            user.Username = newUsername;
            user.PasswordStamp = Guid.NewGuid().ToString("N");
            SaveUsers(users);
            _logger.LogInformation(
                "Renamed user {OldUsername} to {NewUsername}",
                oldUsername,
                newUsername
            );
        }
        UserChanged?.Invoke(oldUsername, UserChangeKind.Renamed);
    }

    public bool TryChangeOwnPassword(string username, string currentPassword, string newPassword)
    {
        if (
            string.IsNullOrEmpty(currentPassword) || !ValidateCredentials(username, currentPassword)
        )
            return false;
        ChangePassword(username, newPassword);
        return true;
    }

    public void ChangePassword(string username, string newPassword, UserAccount? actor = null)
    {
        string changed;
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = FindUser(users, username);
            if (user == null)
                throw new InvalidOperationException("User not found: " + username);
            UserAccount? current = AuthorizeTarget(users, actor, user);
            if (current != null && string.Equals(current.Id, user.Id, StringComparison.Ordinal))
                throw new UserAuthorizationException(
                    "Your own password can only be changed with the current password"
                );
            user.Salt = GenerateSalt();
            user.PasswordHash = HashPassword(newPassword, user.Salt);
            user.NtHash = ComputeNtHashHex(newPassword);
            user.PasswordStamp = Guid.NewGuid().ToString("N");
            user.MustChangePassword = false;
            changed = user.Username;
            SaveUsers(users);
            _logger.LogInformation("Changed password for user {Username}", username);
            if (user.IsAdmin && File.Exists(_credentialsPath))
            {
                try
                {
                    File.Delete(_credentialsPath);
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Could not delete {Path}", _credentialsPath);
                }
            }
        }
        UserChanged?.Invoke(changed, UserChangeKind.PasswordChanged);
    }

    public byte[]? GetNtHash(string username)
    {
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            UserAccount? user = FindUser(users, username);
            if (user == null)
                return null;

            string hash = user.NtHash;
            if (string.IsNullOrEmpty(hash))
                return null;
            return Convert.FromHexString(hash);
        }
    }

    private static string ComputeNtHashHex(string password)
    {
        byte[] ntHash = Md4.ComputeNtHash(password);
        return Convert.ToHexString(ntHash).ToLowerInvariant();
    }

    private void EnsureAdminExists()
    {
        lock (FileLock)
        {
            List<UserAccount> users = LoadUsers();
            if (users.Any(u => u.IsAdmin))
                return;

            string password = GeneratePassword();
            string salt = GenerateSalt();

            UserAccount admin = new UserAccount
            {
                Id = Guid.NewGuid().ToString("N"),
                PasswordStamp = Guid.NewGuid().ToString("N"),
                Username = "admin",
                PasswordHash = HashPassword(password, salt),
                Salt = salt,
                IsAdmin = true,
                Permissions = [],
                CreatedAt = DateTime.UtcNow,
                NtHash = ComputeNtHashHex(password),
            };

            users.Add(admin);
            SaveUsers(users);

            Directory.CreateDirectory(Path.GetDirectoryName(_credentialsPath)!);
            File.WriteAllText(_credentialsPath, "admin:" + password);
            DataDirectoryHardener.HardenFile(_credentialsPath);
            _logger.LogInformation(
                "Generated admin user. Credentials written to {Path}",
                _credentialsPath
            );
        }
    }

    private void RemoveStaleCredentialsFile()
    {
        try
        {
            if (!File.Exists(_credentialsPath))
                return;
            string content = File.ReadAllText(_credentialsPath).Trim();
            int colon = content.IndexOf(':');
            bool stillValid =
                colon > 0 && ValidateCredentials(content[..colon], content[(colon + 1)..]);
            if (!stillValid)
                File.Delete(_credentialsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not clean up {Path}", _credentialsPath);
        }
    }

    private List<UserAccount> LoadUsers()
    {
        if (!File.Exists(_usersPath))
        {
            _cache = null;
            return [];
        }

        try
        {
            FileInfo info = new FileInfo(_usersPath);
            if (
                _cache != null
                && info.LastWriteTimeUtc == _cacheWriteTimeUtc
                && info.Length == _cacheLength
            )
                return _cache;

            string json = File.ReadAllText(_usersPath);
            List<UserAccount> users = JsonSerializer.Deserialize<List<UserAccount>>(json) ?? [];

            bool migrated = false;
            foreach (UserAccount user in users)
            {
                if (_protector != null)
                {
                    migrated |=
                        (user.NtHash.Length > 0 && !user.NtHash.StartsWith(SecretProtector.Prefix))
                        || (
                            user.VmPassword.Length > 0
                            && !user.VmPassword.StartsWith(SecretProtector.Prefix)
                        );
                    user.NtHash = _protector.Unprotect(user.NtHash);
                    user.VmPassword = _protector.Unprotect(user.VmPassword);
                }
                if (string.IsNullOrEmpty(user.Id))
                {
                    user.Id = Guid.NewGuid().ToString("N");
                    migrated = true;
                }
                if (string.IsNullOrEmpty(user.PasswordStamp))
                {
                    user.PasswordStamp = Guid.NewGuid().ToString("N");
                    migrated = true;
                }
            }

            _cache = users;
            _cacheWriteTimeUtc = info.LastWriteTimeUtc;
            _cacheLength = info.Length;
            if (migrated)
                SaveUsers(users);
            return users;
        }
        catch (Exception ex)
        {
            _cache = null;
            _logger.LogError(ex, "Failed to load users from {Path}", _usersPath);
            return [];
        }
    }

    private void SaveUsers(List<UserAccount> users)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_usersPath)!);
        List<UserAccount> toWrite = users;
        if (_protector != null)
        {
            toWrite = [.. users.Select(Clone)];
            foreach (UserAccount user in toWrite)
            {
                user.NtHash = _protector.Protect(user.NtHash);
                user.VmPassword = _protector.Protect(user.VmPassword);
            }
        }
        string json = JsonSerializer.Serialize(toWrite, WriteOptions);
        string tempPath = _usersPath + ".tmp";
        File.WriteAllText(tempPath, json);
        AtomicFile.Replace(tempPath, _usersPath);

        FileInfo info = new FileInfo(_usersPath);
        _cache = users;
        _cacheWriteTimeUtc = info.LastWriteTimeUtc;
        _cacheLength = info.Length;
    }

    private static string HashPassword(string password, string salt)
    {
        byte[] saltBytes = Convert.FromBase64String(salt);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            saltBytes,
            100_000,
            HashAlgorithmName.SHA256,
            32
        );
        return Convert.ToBase64String(hash);
    }

    private static string GenerateSalt()
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        return Convert.ToBase64String(salt);
    }

    private static string GeneratePassword()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(48);
        string raw = Convert
            .ToBase64String(bytes)
            .Replace("+", "")
            .Replace("/", "")
            .Replace("=", "");
        return raw.Substring(0, Math.Min(32, raw.Length));
    }
}

public enum UserChangeKind
{
    PasswordChanged,
    Renamed,
    Deleted,
}
