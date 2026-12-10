using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Rdp;

/// <summary>Works out the address and login a client uses to reach a VM through the agent's RDP proxy.</summary>
public sealed class RdpTargetResolver
{
    private readonly SettingsService _settings;
    private readonly IConfiguration _configuration;

    public RdpTargetResolver(SettingsService settings, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(configuration);
        _settings = settings;
        _configuration = configuration;
    }

    public (string Address, string Username) Resolve(
        string vmName,
        string userName,
        string requestHost
    )
    {
        AppSettings settings = _settings.Load();
        if (!string.IsNullOrWhiteSpace(settings.RdpDomainSuffix))
            return ($"{vmName}.{settings.RdpDomainSuffix.TrimStart('.')}", "VM\\" + userName);

        int proxyPort = _configuration.GetValue("VmManager:RdpProxyPort", 13389);
        int port = proxyPort > 0 ? proxyPort : _configuration.GetValue("VmManager:HttpPort", 18275);
        string configuredHost = settings.EffectiveSecurity.PublicHost?.Trim() ?? "";
        string host = configuredHost.Length > 0 ? configuredHost : requestHost;
        return ($"{host}:{port}", vmName + ":" + userName);
    }
}
