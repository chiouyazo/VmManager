namespace VmManager.Agent.Features.Guest;

public enum GuestOutputKind
{
    StdOut,
    StdErr,
}

public sealed record GuestTarget(string VmName, string Host, string Username, string Password);

public sealed record GuestShellResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Primitive every guest control channel provides: run a PowerShell script with optional
/// text on stdin. File transfer and command execution are built on top of it.
/// </summary>
public interface IGuestShell
{
    string Name { get; }

    int MaxChunkBytes { get; }

    Task<bool> IsAvailableAsync(GuestTarget target, CancellationToken cancellationToken);

    Task<GuestShellResult> RunPowerShellAsync(
        GuestTarget target,
        string script,
        string? stdin,
        Action<GuestOutputKind, string>? onOutput,
        CancellationToken cancellationToken
    );
}

public sealed class GuestUnavailableException : Exception
{
    public GuestUnavailableException(string message)
        : base(message) { }
}

public sealed class GuestVmNotFoundException : Exception
{
    public GuestVmNotFoundException(string vmName)
        : base($"VM '{vmName}' not found.") { }
}
