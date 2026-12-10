namespace VmManager.Contracts.Models;

/// <summary>Label keys the agent sets itself. User labels must not start with <c>vmm.</c>.</summary>
public static class VmLabels
{
    public const string SystemPrefix = "vmm.";
    public const string Template = "vmm.template";
    public const string Pool = "vmm.pool";
    public const string Environment = "vmm.env";
    public const string PoolState = "vmm.pool-state";
    public const string Profiles = "vmm.profiles";

    public static bool IsSystem(string key) =>
        key.StartsWith(SystemPrefix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A named TCP port on a VM that consumers can look up instead of hard-coding it.</summary>
public sealed class VmEndpoint
{
    public string Name { get; set; } = "";
    public int Port { get; set; }
    public string Protocol { get; set; } = "tcp";
    public string Description { get; set; } = "";
}

public sealed class VmMetadata
{
    public Dictionary<string, string> Labels { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public DateTime? ExpiresAt { get; set; }
    public List<VmEndpoint> Endpoints { get; set; } = [];
    public string CreatedBy { get; set; } = "";
}

public sealed class UpdateVmMetadataRequest
{
    /// <summary>Labels to apply. Null leaves labels unchanged.</summary>
    public Dictionary<string, string>? Labels { get; set; }

    /// <summary>When true the given labels are merged into the existing ones, otherwise they replace them.</summary>
    public bool MergeLabels { get; set; }

    /// <summary>Label keys to remove (applied after <see cref="Labels"/>).</summary>
    public List<string> RemoveLabels { get; set; } = [];

    /// <summary>Sets the expiry to now plus this many minutes. The VM is deleted when it expires.</summary>
    public int? TtlMinutes { get; set; }

    public bool ClearTtl { get; set; }
}

public sealed class SetVmEndpointsRequest
{
    public List<VmEndpoint> Endpoints { get; set; } = [];
}

public sealed class VmPortProbeResult
{
    public string Name { get; set; } = "";
    public int Port { get; set; }
    public bool Open { get; set; }
    public int? LatencyMs { get; set; }
}

public sealed class VmNetworkInfo
{
    public string VmName { get; set; } = "";
    public string State { get; set; } = "";
    public string? IpAddress { get; set; }
    public List<string> IpAddresses { get; set; } = [];
    public string? DnsName { get; set; }

    /// <summary>Address clients use for RDP through the agent's RDP proxy, when applicable.</summary>
    public string? RdpProxyUsername { get; set; }

    public List<VmEndpoint> Endpoints { get; set; } = [];
    public List<VmPortProbeResult> Probes { get; set; } = [];
}
