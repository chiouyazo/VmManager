namespace VmManager.Contracts.Models;

public sealed class VmNetworkSpec
{
    public string Bridge { get; set; } = "";
    public int VlanTag { get; set; }
    public string Model { get; set; } = "e1000e";
}

public sealed class CreateTemplateRequest
{
    public string SourceVm { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class CreateVmFromTemplateRequest
{
    public string Name { get; set; } = "";
    public int? MemoryMb { get; set; }
    public int? CpuCount { get; set; }
    public List<VmNetworkSpec> Networks { get; set; } = [];

    public Dictionary<string, string> Labels { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public int? TtlMinutes { get; set; }

    /// <summary>True for a full clone, false for a linked clone, null for the agent's configured default.</summary>
    public bool? FullClone { get; set; }

    /// <summary>Owner of the new VM. Defaults to the caller; others need admin or a service token that may set owners.</summary>
    public string? Owner { get; set; }

    public bool Start { get; set; }
}

public sealed class TaskAccepted
{
    public string TaskId { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class BackgroundTaskInfo
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    public double Progress { get; set; }
    public bool IsComplete { get; set; }
    public bool IsFailed { get; set; }
    public bool IsCancelled { get; set; }
    public string? ErrorMessage { get; set; }
    public List<string> Log { get; set; } = [];
}

/// <summary>Options passed to a backend when cloning a VM from a template.</summary>
public sealed class VmCloneOptions
{
    public bool? FullClone { get; set; }
    public List<VmNetworkSpec> Networks { get; set; } = [];
    public int? MemoryMb { get; set; }
    public int? CpuCount { get; set; }
}
