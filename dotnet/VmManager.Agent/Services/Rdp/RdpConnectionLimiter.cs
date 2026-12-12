namespace VmManager.Agent.Services.Rdp;

public sealed class RdpConnectionLimiter
{
    private readonly object _gate = new object();
    private readonly Dictionary<string, int> _perAddress = new Dictionary<string, int>(
        StringComparer.Ordinal
    );
    private readonly int _maxTotal;
    private readonly int _maxPerAddress;
    private int _total;

    public RdpConnectionLimiter(int maxTotal, int maxPerAddress)
    {
        _maxTotal = maxTotal;
        _maxPerAddress = maxPerAddress;
    }

    public int Active
    {
        get
        {
            lock (_gate)
                return _total;
        }
    }

    public IDisposable? TryAcquire(string? address)
    {
        string key = address ?? "unknown";
        lock (_gate)
        {
            if (_maxTotal > 0 && _total >= _maxTotal)
                return null;
            _perAddress.TryGetValue(key, out int current);
            if (_maxPerAddress > 0 && current >= _maxPerAddress)
                return null;
            _perAddress[key] = current + 1;
            _total++;
        }
        return new Lease(this, key);
    }

    private void Release(string key)
    {
        lock (_gate)
        {
            _total--;
            if (_perAddress.TryGetValue(key, out int current))
            {
                if (current <= 1)
                    _perAddress.Remove(key);
                else
                    _perAddress[key] = current - 1;
            }
        }
    }

    private sealed class Lease : IDisposable
    {
        private readonly RdpConnectionLimiter _owner;
        private readonly string _key;
        private int _disposed;

        public Lease(RdpConnectionLimiter owner, string key)
        {
            _owner = owner;
            _key = key;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _owner.Release(_key);
        }
    }
}
