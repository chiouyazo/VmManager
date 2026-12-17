namespace VmManager.Agent.Services.ImageVms;

/// <summary>A VM to create from a locally extracted image.</summary>
/// <param name="ExtractedFolder">Folder of the extracted image (inside the local VM path).</param>
/// <param name="VmName">Name of the new VM.</param>
/// <param name="MemoryMb">Memory of the new VM.</param>
/// <param name="CpuCount">Virtual CPUs of the new VM.</param>
public sealed record ImageVmRequest(
    string ExtractedFolder,
    string VmName,
    int MemoryMb,
    int CpuCount
)
{
    /// <summary>No adapter on the default switch/bridge: the caller attaches its own networks afterwards.</summary>
    public bool SkipDefaultNetwork { get; init; }

    /// <summary>Clones only: full instead of linked clone; null for the backend's default.</summary>
    public bool? FullClone { get; init; }

    /// <summary>Clones only: networks to attach instead of the default one.</summary>
    public IReadOnlyList<VmNetworkSpec>? Networks { get; init; }
}
