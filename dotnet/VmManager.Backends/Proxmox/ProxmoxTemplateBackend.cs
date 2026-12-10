using VmManager.Contracts.Interfaces;
using VmManager.Contracts.Models;

namespace VmManager.Backends.Proxmox;

public sealed class ProxmoxTemplateBackend : ITemplateBackend
{
    private readonly ProxmoxImportService _import;
    private readonly ProxmoxApiClient _api;

    public ProxmoxTemplateBackend(ProxmoxImportService import, ProxmoxApiClient api)
    {
        ArgumentNullException.ThrowIfNull(import);
        ArgumentNullException.ThrowIfNull(api);
        _import = import;
        _api = api;
    }

    public bool IsSupported => true;

    public Task<int> ConvertVmToTemplateAsync(
        string sourceVmName,
        string templateName,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default
    ) => _import.ConvertVmToTemplateAsync(sourceVmName, templateName, onStatus, cancellationToken);

    public async Task CreateVmFromTemplateAsync(
        int templateVmId,
        string vmName,
        int memoryMb,
        int cpuCount,
        VmCloneOptions options,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        await _import.CreateVmFromTemplateAsync(
            templateVmId,
            vmName,
            memoryMb,
            cpuCount,
            skipDefaultNetwork: false,
            onStatus,
            cancellationToken,
            options.FullClone,
            options.Networks
        );
    }

    public async Task DeleteTemplateAsync(
        int templateVmId,
        CancellationToken cancellationToken = default
    )
    {
        await _api.DeleteAsync(_api.VmPath(templateVmId) + "?purge=1");
    }
}

public sealed class UnsupportedTemplateBackend : ITemplateBackend
{
    public bool IsSupported => false;

    public Task<int> ConvertVmToTemplateAsync(
        string sourceVmName,
        string templateName,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default
    ) => throw Unsupported();

    public Task CreateVmFromTemplateAsync(
        int templateVmId,
        string vmName,
        int memoryMb,
        int cpuCount,
        VmCloneOptions options,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default
    ) => throw Unsupported();

    public Task DeleteTemplateAsync(
        int templateVmId,
        CancellationToken cancellationToken = default
    ) => throw Unsupported();

    private static NotSupportedException Unsupported() =>
        new NotSupportedException("Templates are only supported on the Proxmox backend.");
}
