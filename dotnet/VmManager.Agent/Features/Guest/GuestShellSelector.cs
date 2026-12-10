namespace VmManager.Agent.Features.Guest;

/// <summary>Chooses the guest control channel for a VM.</summary>
public sealed class GuestShellSelector
{
    private readonly IReadOnlyList<IGuestShell> _shells;

    public GuestShellSelector(IEnumerable<IGuestShell> shells)
    {
        ArgumentNullException.ThrowIfNull(shells);
        _shells = shells.ToList();
    }

    public IReadOnlyList<IGuestShell> Shells => _shells;

    public IGuestShell? Find(string name) =>
        _shells.FirstOrDefault(s =>
            string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>Picks the requested transport, or the first available one for <c>auto</c>.</summary>
    public async Task<IGuestShell> SelectAsync(
        GuestTarget target,
        string? transport,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(target);

        if (!string.IsNullOrWhiteSpace(transport) && !IsAuto(transport))
        {
            IGuestShell? requested = Find(transport);
            if (requested == null)
                throw new GuestUnavailableException(
                    $"Transport '{transport}' is not available on this agent."
                );
            return requested;
        }

        foreach (IGuestShell shell in _shells)
        {
            if (await shell.IsAvailableAsync(target, cancellationToken))
                return shell;
        }

        throw new GuestUnavailableException(
            $"No guest control channel is reachable for VM '{target.VmName}' ({target.Host})."
        );
    }

    private static bool IsAuto(string transport) =>
        string.Equals(transport, "auto", StringComparison.OrdinalIgnoreCase);
}
