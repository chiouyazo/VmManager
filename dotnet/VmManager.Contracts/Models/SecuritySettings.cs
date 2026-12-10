namespace VmManager.Contracts.Models;

/// <summary>Security related settings. Every default keeps existing deployments working.</summary>
public class SecuritySettings
{
    public const string DefaultGuestPassword = "Admin123!";
    public const string AuthenticationBasic = "Basic";
    public const string AuthenticationNegotiate = "Negotiate";

    /// <summary>CIDR ranges guests may live in. Empty means the private ranges 10/8, 172.16/12, 192.168/16 and fc00::/7.</summary>
    public List<string> AllowedGuestSubnets { get; set; } = [];
    public bool AllowLoopbackGuests { get; set; }

    public bool WinRmUseHttps { get; set; }
    public int WinRmHttpsPort { get; set; } = 5986;
    public bool WinRmValidateCertificate { get; set; }
    public string WinRmAuthentication { get; set; } = AuthenticationBasic;
    public bool RequireGuestPasswordChange { get; set; }

    /// <summary>Bridges a NIC may attach to. Empty means only the configured Proxmox default bridge.</summary>
    public List<string> AllowedBridges { get; set; } = [];
    public int MaxNicCount { get; set; } = 8;

    /// <summary>Per-VM limits for non-admins. Zero disables the limit.</summary>
    public int MaxVmMemoryMb { get; set; } = 65536;
    public int MaxVmCpuCount { get; set; } = 32;

    /// <summary>Extra browser origins allowed to call the API with credentials. The agent's own origin is always allowed.</summary>
    public List<string> AllowedOrigins { get; set; } = [];
    public bool RequireHttps { get; set; }
    public List<string> KnownProxies { get; set; } = [];
    public string PublicBaseUrl { get; set; } = "";
    public string PublicHost { get; set; } = "";

    public bool AllowPrivateWebhookTargets { get; set; }

    public int MaxFailedLogins { get; set; } = 8;
    public int LoginLockoutMinutes { get; set; } = 5;
    public int MinPasswordLength { get; set; } = 8;

    public int MaxTunnelsPerUser { get; set; } = 20;
    public int TunnelIdleTimeoutSeconds { get; set; } = 3600;

    public int MaxExecJobsPerUser { get; set; } = 8;
    public int MaxConcurrentUploads { get; set; } = 4;
}
