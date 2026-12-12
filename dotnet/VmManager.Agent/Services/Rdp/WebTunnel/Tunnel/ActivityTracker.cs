namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

public sealed class ActivityTracker
{
    private readonly TimeProvider _time;
    private long _lastTicks;

    public ActivityTracker(TimeProvider time)
    {
        _time = time;
        Touch();
    }

    public void Touch()
    {
        Interlocked.Exchange(ref _lastTicks, _time.GetUtcNow().UtcTicks);
    }

    public bool IsIdle(TimeSpan limit)
    {
        long last = Interlocked.Read(ref _lastTicks);
        return _time.GetUtcNow().UtcTicks - last >= limit.Ticks;
    }

    public static bool CountsAsActivity(string opcode)
    {
        return opcode is not ("sync" or "nop" or "");
    }
}
