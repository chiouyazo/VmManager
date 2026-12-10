using System.Security.Claims;
using System.Text.Json;
using VmManager.Backends.Shared;

namespace VmManager.Agent.Services;

/// <summary>Decides which settings groups a caller may change. Shared by the API and the web UI.</summary>
public static class SettingsAccessPolicy
{
    public const string SecretPlaceholder = "********";

    public static string? CheckChange(
        ClaimsPrincipal user,
        AuthorizationService authorization,
        AppSettings current,
        AppSettings incoming
    )
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(incoming);

        bool feedsChanged = !FeedsEqual(current.Feeds, incoming.Feeds);
        bool scriptsChanged =
            current.PostCreationScript != incoming.PostCreationScript
            || current.PostStartupScript != incoming.PostStartupScript;
        bool defaultsChanged =
            current.DefaultMemoryMb != incoming.DefaultMemoryMb
            || current.DefaultCpuCount != incoming.DefaultCpuCount
            || current.DefaultVmUsername != incoming.DefaultVmUsername
            || current.DefaultVmPassword != incoming.DefaultVmPassword
            || current.DefaultLocale != incoming.DefaultLocale
            || current.DefaultKeyboardLayout != incoming.DefaultKeyboardLayout
            || current.DefaultTimezone != incoming.DefaultTimezone
            || current.ApplyLocaleOnCreate != incoming.ApplyLocaleOnCreate
            || current.RenameComputerToVmName != incoming.RenameComputerToVmName
            || current.AutoCleanupUnusedNetworks != incoming.AutoCleanupUnusedNetworks;

        if (feedsChanged && !authorization.HasPermission(user, Permission.SettingsManageFeeds))
            return "Changing feeds requires the settings.manage-feeds permission.";
        if (scriptsChanged && !authorization.HasPermission(user, Permission.SettingsEditScripts))
            return "Changing scripts requires the settings.edit-scripts permission.";
        if (
            defaultsChanged && !authorization.HasPermission(user, Permission.SettingsEditVmDefaults)
        )
            return "Changing VM defaults requires the settings.edit-vm-defaults permission.";
        if (AdminSection(current) != AdminSection(incoming) && !user.IsInRole("Admin"))
            return "Changing SMTP, Proxmox, tunnel, recovery, quota, monitoring, security or path settings requires an administrator.";
        return null;
    }

    public static string AdminSection(AppSettings s) =>
        JsonSerializer.Serialize(
            new
            {
                s.HasCompletedSetup,
                s.LocalVmPath,
                s.VmBackend,
                s.RdpDomainSuffix,
                s.SmtpHost,
                s.SmtpPort,
                s.SmtpUsername,
                s.SmtpPassword,
                s.SmtpFromAddress,
                s.SmtpUseTls,
                s.SmtpEnabled,
                s.MaxTotalVms,
                s.DefaultUserMaxVms,
                s.StaleVmReminderDays,
                s.DefaultEnvTtlMinutes,
                s.MaxEnvTtlMinutes,
                s.EnvExpiryWarnLeadMinutes,
                s.EnvCleanupIntervalMinutes,
                s.DevEphemeralFeed,
                s.TunnelRegisteredEndpointsOnly,
                s.EnvRecoveryMode,
                s.Proxmox,
                s.Monitoring,
                Security = s.Security ?? new SecuritySettings(),
            }
        );

    public static void RestoreSecrets(AppSettings current, AppSettings incoming)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(incoming);
        incoming.Feeds ??= [];
        if (incoming.DefaultVmPassword == SecretPlaceholder)
            incoming.DefaultVmPassword = current.DefaultVmPassword;

        bool smtpTargetUnchanged =
            string.Equals(incoming.SmtpHost, current.SmtpHost, StringComparison.OrdinalIgnoreCase)
            && incoming.SmtpPort == current.SmtpPort;
        if (incoming.SmtpPassword == SecretPlaceholder)
            incoming.SmtpPassword = smtpTargetUnchanged ? current.SmtpPassword : "";

        if (incoming.Proxmox != null && incoming.Proxmox.ApiTokenSecret == SecretPlaceholder)
        {
            bool sameApi =
                current.Proxmox != null
                && string.Equals(
                    incoming.Proxmox.ApiUrl?.TrimEnd('/'),
                    current.Proxmox.ApiUrl?.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase
                );
            incoming.Proxmox.ApiTokenSecret = sameApi ? current.Proxmox!.ApiTokenSecret : "";
        }

        foreach (FeedConfiguration feed in incoming.Feeds)
        {
            if (feed.Password != SecretPlaceholder)
                continue;
            string id = FeedConfiguration.ComputeId(feed.Type, feed.Url, feed.Repository);
            feed.Password = current.Feeds.FirstOrDefault(f => f.Id == id)?.Password;
        }
    }

    public static string? ValidateSecurity(SecuritySettings? security)
    {
        if (security == null)
            return null;
        foreach (string subnet in security.AllowedGuestSubnets ?? [])
        {
            if (!GuestNetworkPolicy.IsValidCidr(subnet))
                return $"'{subnet}' is not a valid CIDR range.";
        }
        if (security.MinPasswordLength is < 1 or > 128)
            return "MinPasswordLength must be between 1 and 128.";
        if (security.MaxNicCount is < 1 or > 64)
            return "MaxNicCount must be between 1 and 64.";
        if (security.WinRmHttpsPort is < 1 or > 65535)
            return "WinRmHttpsPort must be a valid port.";
        if (
            security.WinRmAuthentication
            is not (
                SecuritySettings.AuthenticationBasic
                or SecuritySettings.AuthenticationNegotiate
            )
        )
            return "WinRmAuthentication must be Basic or Negotiate.";
        if (
            security.WinRmAuthentication == SecuritySettings.AuthenticationNegotiate
            && !security.WinRmUseHttps
        )
            return "Negotiate authentication requires WinRmUseHttps.";
        foreach (string origin in security.AllowedOrigins ?? [])
        {
            if (
                !Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri)
                || uri.PathAndQuery != "/"
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            )
                return $"'{origin}' is not a valid origin (scheme://host[:port]).";
        }
        if (
            !string.IsNullOrWhiteSpace(security.PublicBaseUrl)
            && !Uri.TryCreate(security.PublicBaseUrl, UriKind.Absolute, out _)
        )
            return "PublicBaseUrl must be an absolute URL.";
        return null;
    }

    private static bool FeedsEqual(List<FeedConfiguration> a, List<FeedConfiguration> b)
    {
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (
                a[i].Id != b[i].Id
                || a[i].Name != b[i].Name
                || a[i].Url != b[i].Url
                || a[i].Repository != b[i].Repository
                || a[i].Username != b[i].Username
                || a[i].Password != b[i].Password
                || a[i].Type != b[i].Type
            )
                return false;
        }
        return true;
    }
}
