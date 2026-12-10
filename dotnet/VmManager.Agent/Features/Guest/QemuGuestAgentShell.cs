using System.Text;
using VmManager.Backends.Proxmox;

namespace VmManager.Agent.Features.Guest;

/// <summary>
/// Guest channel over the QEMU guest agent (Proxmox). Output only becomes available after the
/// process exits, so there is no live streaming on this transport.
/// </summary>
public sealed class QemuGuestAgentShell : IGuestShell
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(750);

    private readonly ProxmoxGuestAgentClient _client;

    public QemuGuestAgentShell(ProxmoxGuestAgentClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    public string Name => "qga";

    public int MaxChunkBytes => 32 * 1024;

    public async Task<bool> IsAvailableAsync(
        GuestTarget target,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        return await _client.PingAsync(target.VmName);
    }

    public async Task<GuestShellResult> RunPowerShellAsync(
        GuestTarget target,
        string script,
        string? stdin,
        Action<GuestOutputKind, string>? onOutput,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(target);
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        long pid;
        try
        {
            pid = await _client.ExecAsync(
                target.VmName,
                ["powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded],
                stdin
            );
        }
        catch (ProxmoxApiException ex)
        {
            throw new GuestUnavailableException(
                $"Guest agent exec failed for {target.VmName}: {ex.Message}"
            );
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            QgaExecStatus status = await _client.GetExecStatusAsync(target.VmName, pid);
            if (status.Exited)
            {
                if (status.StdOut.Length > 0)
                    onOutput?.Invoke(GuestOutputKind.StdOut, status.StdOut);
                if (status.StdErr.Length > 0)
                    onOutput?.Invoke(GuestOutputKind.StdErr, status.StdErr);
                return new GuestShellResult(status.ExitCode, status.StdOut, status.StdErr);
            }
            await Task.Delay(PollInterval, cancellationToken);
        }
    }
}
