using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using VmManager.Agent.Services.Rdp.Web.Models;

namespace VmManager.Agent.Services.Rdp.Web;

public sealed class ShareStore
{
    private readonly ConcurrentDictionary<string, ShareGrant> _grants =
        new ConcurrentDictionary<string, ShareGrant>();
    private readonly object _createGate = new object();
    private readonly TimeProvider _time;

    public ShareStore(TimeProvider time)
    {
        _time = time;
    }

    public string? Create(string sessionId, bool readOnly, TimeSpan lifetime, int maxPerSession)
    {
        lock (_createGate)
        {
            DateTimeOffset now = _time.GetUtcNow();
            int active = 0;
            foreach (KeyValuePair<string, ShareGrant> pair in _grants)
            {
                if (pair.Value.ExpiresAt <= now)
                    _grants.TryRemove(pair.Key, out ShareGrant? _);
                else if (pair.Value.SessionId == sessionId)
                    active++;
            }

            if (maxPerSession > 0 && active >= maxPerSession)
                return null;

            string token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));
            _grants[token] = new ShareGrant(sessionId, readOnly, now + lifetime);
            return token;
        }
    }

    public bool TryGet(string token, out ShareGrant grant)
    {
        grant = new ShareGrant("", true, DateTimeOffset.MinValue);
        if (!_grants.TryGetValue(token, out ShareGrant? found))
            return false;

        if (found.ExpiresAt <= _time.GetUtcNow())
        {
            _grants.TryRemove(token, out ShareGrant? _);
            return false;
        }

        grant = found;
        return true;
    }

    public int CountForSession(string sessionId)
    {
        DateTimeOffset now = _time.GetUtcNow();
        return _grants.Values.Count(grant => grant.SessionId == sessionId && grant.ExpiresAt > now);
    }

    public void RemoveForSession(string sessionId)
    {
        foreach (KeyValuePair<string, ShareGrant> pair in _grants)
        {
            if (pair.Value.SessionId == sessionId)
                _grants.TryRemove(pair.Key, out ShareGrant? _);
        }
    }
}
