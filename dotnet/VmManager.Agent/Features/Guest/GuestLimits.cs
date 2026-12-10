using System.Collections.Concurrent;

namespace VmManager.Agent.Features.Guest;

public sealed class GuestLimitException : Exception
{
    public GuestLimitException(string message)
        : base(message) { }
}

/// <summary>Counts concurrent uploads per user.</summary>
public sealed class GuestLimits
{
    private readonly ConcurrentDictionary<string, int> _uploads = new ConcurrentDictionary<
        string,
        int
    >(StringComparer.OrdinalIgnoreCase);

    public IDisposable? TryBeginUpload(string user, int limit)
    {
        int count = _uploads.AddOrUpdate(user, 1, (_, current) => current + 1);
        if (limit > 0 && count > limit)
        {
            End(user);
            return null;
        }
        return new Lease(this, user);
    }

    public int ActiveUploads(string user) => _uploads.GetValueOrDefault(user);

    private void End(string user) =>
        _uploads.AddOrUpdate(user, 0, (_, current) => Math.Max(0, current - 1));

    private sealed class Lease : IDisposable
    {
        private readonly GuestLimits _owner;
        private readonly string _user;
        private int _released;

        public Lease(GuestLimits owner, string user)
        {
            _owner = owner;
            _user = user;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                _owner.End(_user);
        }
    }
}
