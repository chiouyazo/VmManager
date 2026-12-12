namespace VmManager.Agent.Services.Rdp;

public static class RdpTimeouts
{
    public static readonly TimeSpan FirstByte = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan X224 = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan Tls = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan Ntlm = TimeSpan.FromSeconds(30);

    public static CancellationTokenSource CreateLinked(
        CancellationToken cancellationToken,
        TimeSpan timeout
    )
    {
        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        source.CancelAfter(timeout);
        return source;
    }
}
