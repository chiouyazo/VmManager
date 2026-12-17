using VmManager.Backends.Proxmox;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Services.ImageVms;

/// <summary>Image templates on Proxmox, used when the import method is disk passthrough.</summary>
public sealed class ProxmoxImageTemplateBackend : IImageTemplateBackend
{
    private readonly ProxmoxService _proxmox;
    private readonly ProxmoxApiClient _api;
    private readonly SettingsService _settings;

    public ProxmoxImageTemplateBackend(
        ProxmoxService proxmox,
        ProxmoxApiClient api,
        SettingsService settings
    )
    {
        ArgumentNullException.ThrowIfNull(proxmox);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(settings);
        _proxmox = proxmox;
        _api = api;
        _settings = settings;
    }

    public bool IsEnabled => _settings.Load().Proxmox?.ImportMethod == "DiskPassthrough";

    public Task<int> CreateTemplateAsync(
        string diskPath,
        Action<string>? onStatus,
        CancellationToken cancellationToken
    ) => _proxmox.Import.CreateTemplateAsync(diskPath, onStatus, cancellationToken);

    public Task CreateVmFromTemplateAsync(
        int templateId,
        ImageVmRequest request,
        Action<string>? onStatus,
        CancellationToken cancellationToken
    ) =>
        _proxmox.Import.CreateVmFromTemplateAsync(
            templateId,
            request.VmName,
            request.MemoryMb,
            request.CpuCount,
            request.SkipDefaultNetwork,
            onStatus,
            cancellationToken,
            request.FullClone,
            request.Networks
        );

    public Task DeleteTemplateAsync(int templateId) =>
        _api.DeleteAsync(_api.VmPath(templateId) + "?purge=1");
}
