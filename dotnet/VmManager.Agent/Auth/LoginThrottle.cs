using System.Collections.Concurrent;

namespace VmManager.Agent.Auth;

/// <summary>Limits password guessing per user and address, with lockouts that grow on repeated abuse.</summary>
public sealed class LoginThrottle
{
    private const int AddressFactor = 4;
    private const int UserFactor = 10;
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

    public bool IsBlocked(string username, string? address, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (_settings.Load().EffectiveSecurity.MaxFailedLogins <= 0)
            return false;

        DateTime now = _time.GetUtcNow().UtcDateTime;
        foreach (string key in Keys(username, address))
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

    public void RecordFailure(string username, string? address)
    {
        SecuritySettings security = _settings.Load().EffectiveSecurity;
        int limit = security.MaxFailedLogins;
        if (limit <= 0)
            return;

        DateTime now = _time.GetUtcNow().UtcDateTime;
        TimeSpan baseLockout = TimeSpan.FromMinutes(Math.Max(1, security.LoginLockoutMinutes));
        foreach ((string key, int threshold) in Thresholds(username, address, limit))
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
        if (_entries.TryGetValue(PairKey(username, address), out Entry? entry))
        {
            lock (entry.Gate)
            {
                entry.Failures = 0;
                entry.Lockouts = 0;
            }
        }
    }

    private static string PairKey(string username, string? address) =>
        "p:" + username + "|" + (address ?? "unknown");

    private static IEnumerable<string> Keys(string username, string? address)
    {
        yield return PairKey(username, address);
        yield return "a:" + (address ?? "unknown");
        yield return "u:" + username;
    }

    private static IEnumerable<(string Key, int Threshold)> Thresholds(
        string username,
        string? address,
        int limit
    )
    {
        yield return (PairKey(username, address), limit);
        yield return ("a:" + (address ?? "unknown"), limit * AddressFactor);
        yield return ("u:" + username, limit * UserFactor);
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
