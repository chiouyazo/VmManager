using VmManager.Contracts.Models;

namespace VmManager.Contracts.Interfaces;

/// <summary>Backend capability for reusable VM templates (Proxmox templates with linked or full clones).</summary>
public interface ITemplateBackend
{
    bool IsSupported { get; }

    Task<int> ConvertVmToTemplateAsync(
        string sourceVmName,
        string templateName,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default
    );

    Task CreateVmFromTemplateAsync(
        int templateVmId,
        string vmName,
        int memoryMb,
        int cpuCount,
        VmCloneOptions options,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default
    );

    Task DeleteTemplateAsync(int templateVmId, CancellationToken cancellationToken = default);
}
