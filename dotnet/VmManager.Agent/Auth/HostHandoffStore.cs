using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace VmManager.Agent.Auth;

public sealed class HostHandoffStore
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, Handoff> _handoffs =
        new ConcurrentDictionary<string, Handoff>();
    private readonly TimeProvider _time;

    public HostHandoffStore(TimeProvider time)
    {
        _time = time;
    }

    public string Create(string username, string host)
    {
        Purge();
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _handoffs[token] = new Handoff(
            username,
            host.ToLowerInvariant(),
            _time.GetUtcNow() + Lifetime
        );
        return token;
    }

    public bool TryRedeem(string? token, string host, out string username)
    {
        username = "";
        if (string.IsNullOrEmpty(token) || !_handoffs.TryRemove(token, out Handoff? handoff))
            return false;
        if (handoff.Expires < _time.GetUtcNow() || handoff.Host != host.ToLowerInvariant())
            return false;
        username = handoff.Username;
        return true;
    }

    private void Purge()
    {
        DateTimeOffset now = _time.GetUtcNow();
        foreach (KeyValuePair<string, Handoff> entry in _handoffs)
        {
            if (entry.Value.Expires < now)
                _handoffs.TryRemove(entry.Key, out _);
        }
    }

    private sealed record Handoff(string Username, string Host, DateTimeOffset Expires);
}
