using VmManager.Agent.Services.Rdp;

namespace VmManager.Agent.Services.Helper;

public class VmAccessResolverService
{
    private readonly SettingsService _settingsService;
    private readonly UserService _userService;

    public VmAccessResolverService(SettingsService settingsService, UserService userService)
    {
        _settingsService = settingsService;
        _userService = userService;
    }

    public string? ResolveVmNameFromHost(string? url)
    {
        if (string.IsNullOrEmpty(url))
            return null;

        AppSettings settings = _settingsService.Load();
        string suffix = "." + settings.RdpDomainSuffix.TrimStart('.');

        if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return url[..^suffix.Length];

        return null;
    }

    public (string VmName, string Username) ResolveVmAndUsernameFromRequest(
        ClientAuthResult authResult
    )
    {
        AppSettings settings = _settingsService.Load();

        // Mode 1: SNI hostname (e.g. myVm.lab.myDomain.com)
        if (
            !string.IsNullOrEmpty(authResult.SniHostname)
            && !string.IsNullOrEmpty(settings.RdpDomainSuffix)
        )
        {
            string? vmName = ResolveVmNameFromHost(authResult.SniHostname);
            if (vmName != null)
            {
                string resolvedUsername = authResult.Username;
                if (
                    _userService.GetByUsername(resolvedUsername) == null
                    && !string.IsNullOrEmpty(authResult.Domain)
                )
                {
                    resolvedUsername = authResult.Domain + "\\" + authResult.Username;
                }
                return (vmName, resolvedUsername);
            }
        }

        // Mode 2: Username prefix (e.g. myVm:meow@purr.de)
        int colonIndex = authResult.Username.IndexOf(':');
        if (colonIndex > 0)
        {
            string vmName = authResult.Username[..colonIndex];
            string username = authResult.Username[(colonIndex + 1)..];
            return (vmName, username);
        }

        throw new InvalidOperationException(
            "Cannot determine VM name. Use vmName:username format or configure RdpDomainSuffix for DNS mode."
        );
    }
}
