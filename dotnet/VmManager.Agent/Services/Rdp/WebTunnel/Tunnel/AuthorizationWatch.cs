namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

public static class AuthorizationWatch
{
    public static async Task<bool> WaitForRevocationAsync(
        Func<bool> stillAuthorized,
        TimeSpan interval,
        TimeProvider time,
        CancellationToken cancellationToken
    )
    {
        if (interval <= TimeSpan.Zero)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return false;
        }

        while (true)
        {
            await Task.Delay(interval, time, cancellationToken);
            if (!stillAuthorized())
                return true;
        }
    }
}
