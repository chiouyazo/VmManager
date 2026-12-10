namespace VmManager.Contracts.Models;

public sealed class PoolDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>Name of a VM template to clone. Takes precedence over <see cref="Image"/>.</summary>
    public string Template { get; set; } = "";

    public string Image { get; set; } = "";
    public string Version { get; set; } = "";
    public int MemoryMb { get; set; } = 4096;
    public int CpuCount { get; set; } = 4;
    public int TargetSize { get; set; } = 1;

    /// <summary>Upper bound for warming plus ready VMs of this pool. 0 means <see cref="TargetSize"/>.</summary>
    public int MaxSize { get; set; }

    public Dictionary<string, string> Labels { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Lifetime in minutes starting at claim time. 0 uses the agent default.</summary>
    public int ClaimTtlMinutes { get; set; }

    public List<string> ShellProfiles { get; set; } = [];
    public bool? FullClone { get; set; }
    public List<VmNetworkSpec> Networks { get; set; } = [];
    public string WarmupScript { get; set; } = "";
    public int WarmupTimeoutSeconds { get; set; } = 900;
    public bool Enabled { get; set; } = true;

    /// <summary>Ready VMs older than this many minutes are replaced. 0 keeps them forever.</summary>
    public int MaxAgeMinutes { get; set; }

    /// <summary>Stops warming and removes ready VMs when nobody claimed from the pool for this many minutes. 0 disables.</summary>
    public int IdleTtlMinutes { get; set; }
}

public sealed class PoolMetrics
{
    public string PoolId { get; set; } = "";
    public int Target { get; set; }
    public int Ready { get; set; }
    public int Warming { get; set; }
    public int Claimed { get; set; }
    public int Failed { get; set; }
    public long TotalClaims { get; set; }
    public long ClaimsFromStock { get; set; }
    public long ClaimsTimedOut { get; set; }
    public long WarmFailures { get; set; }
    public double AverageWaitMs { get; set; }
    public double AverageWarmSeconds { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastReplenishAt { get; set; }
}

public sealed class ClaimPoolRequest
{
    public string? Owner { get; set; }
    public int? TtlMinutes { get; set; }

    public Dictionary<string, string> Labels { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long to wait for a VM when the pool is empty. 0 fails immediately with 409.</summary>
    public int WaitSeconds { get; set; }
}

public sealed class ClaimPoolResponse
{
    public string VmName { get; set; } = "";
    public string PoolId { get; set; } = "";
    public string Owner { get; set; } = "";
    public string? IpAddress { get; set; }
    public string? RdpTarget { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public Dictionary<string, string> Labels { get; set; } = [];
    public long WaitedMs { get; set; }
    public bool FromStock { get; set; }
}

[System.Text.Json.Serialization.JsonConverter(
    typeof(System.Text.Json.Serialization.JsonStringEnumConverter)
)]
public enum PoolVmState
{
    Warming,
    Ready,
    Claimed,
    Failed,
}

public sealed class PoolVmInfo
{
    public string PoolId { get; set; } = "";
    public string VmName { get; set; } = "";
    public PoolVmState State { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReadyAt { get; set; }
    public DateTime? ClaimedAt { get; set; }
    public string? ClaimedBy { get; set; }
    public string? Error { get; set; }
}
