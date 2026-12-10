using Serilog;
using VmManager.Backends.Shared;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Guest;

public sealed class GuestCredentialResolver
{
    private readonly VmCredentialStore _credentialStore;
    private readonly UserService _users;
    private readonly IVmTrackingService _tracking;
    private readonly SettingsService _settings;
    private readonly IVmIpResolver _ipResolver;

    public GuestCredentialResolver(
        VmCredentialStore credentialStore,
        UserService users,
        IVmTrackingService tracking,
        SettingsService settings,
        IVmIpResolver ipResolver
    )
    {
        ArgumentNullException.ThrowIfNull(credentialStore);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(tracking);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(ipResolver);
        _credentialStore = credentialStore;
        _users = users;
        _tracking = tracking;
        _settings = settings;
        _ipResolver = ipResolver;
    }

    /// <summary>
    /// Resolves guest login and address. Order: explicit run-as, per-user per-VM, per-user,
    /// per-VM default, agent default.
    /// </summary>
    public async Task<GuestTarget> ResolveAsync(
        string vmName,
        string callerName,
        GuestRunAs? runAs,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vmName);

        string? ip = await _ipResolver.ResolveIpAsync(vmName, cancellationToken);
        if (string.IsNullOrWhiteSpace(ip))
            throw new GuestUnavailableException($"VM '{vmName}' has no IP address. Is it running?");

        SecuritySettings security = _settings.Load().EffectiveSecurity;
        if (!GuestNetworkPolicy.IsAllowed(ip, security, out string reason))
        {
            Log.Warning(
                "Refusing guest access to {VmName}: address {Ip} rejected ({Reason})",
                vmName,
                ip,
                reason
            );
            throw new GuestUnavailableException(
                $"The address of VM '{vmName}' is not an allowed guest address: {reason}."
            );
        }

        (string user, string password) = ResolveCredentials(vmName, callerName, runAs);
        return new GuestTarget(vmName, ip, user, password);
    }

    private (string User, string Password) ResolveCredentials(
        string vmName,
        string callerName,
        GuestRunAs? runAs
    )
    {
        if (!string.IsNullOrWhiteSpace(runAs?.Username))
            return (runAs.Username, runAs.Password ?? "");

        (string? perVmUser, string? perVmPassword) = _credentialStore.GetCredentials(
            vmName,
            callerName
        );
        if (!string.IsNullOrEmpty(perVmUser))
            return (perVmUser, perVmPassword ?? "");

        UserAccount? account = _users.GetByUsername(callerName);
        if (account != null && !string.IsNullOrEmpty(account.VmUsername))
            return (account.VmUsername, account.VmPassword);

        (string? defaultUser, string? defaultPassword) = _tracking.GetVmCredentials(vmName);
        if (!string.IsNullOrEmpty(defaultUser))
            return (defaultUser, defaultPassword ?? "");

        AppSettings settings = _settings.Load();
        if (
            settings.EffectiveSecurity.RequireGuestPasswordChange
            && settings.DefaultVmPassword == SecuritySettings.DefaultGuestPassword
        )
            throw new GuestUnavailableException(
                "The default guest password is still the factory default. Change DefaultVmPassword in the settings."
            );
        return (settings.DefaultVmUsername, settings.DefaultVmPassword);
    }
}
