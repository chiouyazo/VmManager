namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

public sealed class SessionInfo
{
    private readonly object _gate = new object();
    private CancellationTokenSource _joiners = new CancellationTokenSource();
    private bool _closed;

    public SessionInfo(string tunnelId, string vm, string owner, bool readOnly = false)
    {
        TunnelId = tunnelId;
        Vm = vm;
        Owner = owner;
        ReadOnly = readOnly;
    }

    public string TunnelId { get; }

    public string Vm { get; }

    public string Owner { get; }

    public bool ReadOnly { get; }

    public string GuacdConnectionId { get; set; } = "";

    public CancellationToken JoinersToken
    {
        get
        {
            lock (_gate)
                return _closed ? new CancellationToken(true) : _joiners.Token;
        }
    }

    public void DisconnectJoiners() => Reset(false);

    public void Close() => Reset(true);

    private void Reset(bool close)
    {
        CancellationTokenSource previous;
        lock (_gate)
        {
            previous = _joiners;
            _joiners = new CancellationTokenSource();
            _closed |= close;
        }

        previous.Cancel();
        previous.Dispose();
    }
}
