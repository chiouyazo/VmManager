namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

public sealed class SessionRegistry
{
    private readonly object _gate = new object();
    private readonly Dictionary<string, SessionInfo> _sessions =
        new Dictionary<string, SessionInfo>();

    public bool TryAdd(SessionInfo session, int maxPerOwner, int maxPerVm)
    {
        lock (_gate)
        {
            if (
                maxPerOwner > 0
                && _sessions.Values.Count(entry => entry.Owner == session.Owner) >= maxPerOwner
            )
                return false;

            if (
                maxPerVm > 0
                && _sessions.Values.Count(entry =>
                    string.Equals(entry.Vm, session.Vm, StringComparison.OrdinalIgnoreCase)
                ) >= maxPerVm
            )
                return false;

            _sessions[session.TunnelId] = session;
            return true;
        }
    }

    public bool TryGet(string tunnelId, out SessionInfo session)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(tunnelId, out SessionInfo? found))
            {
                session = found;
                return true;
            }
        }

        session = new SessionInfo("", "", "");
        return false;
    }

    public bool TryFindByGuacdConnection(string guacdConnectionId, out SessionInfo session)
    {
        lock (_gate)
        {
            SessionInfo? found = _sessions.Values.FirstOrDefault(entry =>
                entry.GuacdConnectionId == guacdConnectionId
            );
            if (found != null)
            {
                session = found;
                return true;
            }
        }

        session = new SessionInfo("", "", "");
        return false;
    }

    public void Remove(string tunnelId)
    {
        lock (_gate)
            _sessions.Remove(tunnelId);
    }
}
