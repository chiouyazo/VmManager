using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace VmManager.Agent.Auth;

/// <summary>
/// Limits password guessing per source address and per user and source pair with lockouts that grow on repeated abuse.
/// Failures against a user from many sources only slow down further failed attempts and never block a correct login.
/// </summary>
public sealed class LoginThrottle
{
    private const int AddressFactor = 4;
    private const int UserFactor = 10;
    private const string UnknownAddress = "unknown";
    private static readonly TimeSpan MaxLockout = TimeSpan.FromHours(1);
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    private readonly SettingsService _settings;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Entry> _entries = new ConcurrentDictionary<
        string,
        Entry
    >(StringComparer.OrdinalIgnoreCase);

    public LoginThrottle(SettingsService settings, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(time);
        _settings = settings;
        _time = time;
    }

    private sealed class Entry
    {
        public readonly object Gate = new object();
        public int Failures;
        public int Lockouts;
        public DateTime WindowStart;
        public DateTime LockedUntil;
    }

    public static string NormalizeAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || !IPAddress.TryParse(address, out IPAddress? ip))
            return string.IsNullOrWhiteSpace(address) ? UnknownAddress : address.Trim();

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
            return ip.ToString();

        byte[] bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    private static bool IsDistinguishableSource(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;
        if (!IPAddress.TryParse(address, out IPAddress? ip))
            return true;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        return !IPAddress.IsLoopback(ip);
    }

    public bool IsBlocked(string username, string? address, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (_settings.Load().EffectiveSecurity.MaxFailedLogins <= 0)
            return false;

        DateTime now = _time.GetUtcNow().UtcDateTime;
        foreach ((string key, int _) in Thresholds(username, address, 1, includeUser: false))
        {
            if (!_entries.TryGetValue(key, out Entry? entry))
                continue;
            lock (entry.Gate)
            {
                if (entry.LockedUntil > now && entry.LockedUntil - now > retryAfter)
                    retryAfter = entry.LockedUntil - now;
            }
        }
        return retryAfter > TimeSpan.Zero;
    }

    public TimeSpan GetFailureDelay(string username)
    {
        if (_settings.Load().EffectiveSecurity.MaxFailedLogins <= 0)
            return TimeSpan.Zero;
        if (!_entries.TryGetValue(UserKey(username), out Entry? entry))
            return TimeSpan.Zero;

        DateTime now = _time.GetUtcNow().UtcDateTime;
        lock (entry.Gate)
        {
            return entry.LockedUntil > now
                ? TimeSpan.FromSeconds(Math.Min(5, 1 + entry.Lockouts))
                : TimeSpan.Zero;
        }
    }

    public void RecordFailure(string username, string? address)
    {
        SecuritySettings security = _settings.Load().EffectiveSecurity;
        int limit = security.MaxFailedLogins;
        if (limit <= 0)
            return;

        DateTime now = _time.GetUtcNow().UtcDateTime;
        TimeSpan baseLockout = TimeSpan.FromMinutes(Math.Max(1, security.LoginLockoutMinutes));
        foreach ((string key, int threshold) in Thresholds(username, address, limit, true))
        {
            Entry entry = _entries.GetOrAdd(key, _ => new Entry());
            lock (entry.Gate)
            {
                if (now - entry.WindowStart > FailureWindow)
                {
                    entry.WindowStart = now;
                    entry.Failures = 0;
                }
                entry.Failures++;
                if (entry.Failures < threshold)
                    continue;

                TimeSpan lockout = TimeSpan.FromTicks(
                    Math.Min(
                        MaxLockout.Ticks,
                        baseLockout.Ticks * (1L << Math.Min(entry.Lockouts, 10))
                    )
                );
                entry.LockedUntil = now + lockout;
                entry.Lockouts++;
                entry.Failures = 0;
            }
        }

        if (_entries.Count > 10_000)
            Prune(now);
    }

    public void RecordSuccess(string username, string? address)
    {
        foreach (string key in new[] { PairKey(username, address), UserKey(username) })
        {
            if (!_entries.TryGetValue(key, out Entry? entry))
                continue;
            lock (entry.Gate)
            {
                entry.Failures = 0;
                entry.Lockouts = 0;
                entry.LockedUntil = DateTime.MinValue;
            }
        }
    }

    private static string PairKey(string username, string? address) =>
        "p:" + username + "|" + NormalizeAddress(address);

    private static string UserKey(string username) => "u:" + username;

    private static IEnumerable<(string Key, int Threshold)> Thresholds(
        string username,
        string? address,
        int limit,
        bool includeUser
    )
    {
        yield return (PairKey(username, address), limit);
        if (IsDistinguishableSource(address))
            yield return ("a:" + NormalizeAddress(address), limit * AddressFactor);
        if (includeUser)
            yield return (UserKey(username), limit * UserFactor);
    }

    private void Prune(DateTime now)
    {
        foreach (KeyValuePair<string, Entry> pair in _entries)
        {
            lock (pair.Value.Gate)
            {
                if (pair.Value.LockedUntil < now && now - pair.Value.WindowStart > FailureWindow)
                    _entries.TryRemove(pair.Key, out _);
            }
        }
    }
}
