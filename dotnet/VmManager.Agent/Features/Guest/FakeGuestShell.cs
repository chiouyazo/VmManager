namespace VmManager.Agent.Features.Guest;

/// <summary>Guest channel of the Fake backend. It never executes anything; it only echoes.</summary>
public sealed class FakeGuestShell : IGuestShell
{
    public string Name => "fake";

    public int MaxChunkBytes => 64 * 1024;

    public Task<bool> IsAvailableAsync(GuestTarget target, CancellationToken cancellationToken) =>
        Task.FromResult(true);

    public Task<GuestShellResult> RunPowerShellAsync(
        GuestTarget target,
        string script,
        string? stdin,
        Action<GuestOutputKind, string>? onOutput,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(target);
        string text = $"[fake guest {target.VmName}] {script.Length} chars of script ignored\n";
        onOutput?.Invoke(GuestOutputKind.StdOut, text);
        return Task.FromResult(new GuestShellResult(0, text, ""));
    }
}
