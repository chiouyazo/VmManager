using System.Collections.Concurrent;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Services.ImageVms;

public sealed class ImageVmFactory
{
    private readonly IVmBackend _backend;
    private readonly SettingsService _settings;
    private readonly ProxmoxTemplateRegistry? _registry;
    private readonly IImageTemplateBackend? _templates;
    private readonly ILogger<ImageVmFactory> _logger;

    // One template per image: two VMs requested at once must not both create one.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _templateLocks = new(
        StringComparer.OrdinalIgnoreCase
    );

    public ImageVmFactory(
        IVmBackend backend,
        SettingsService settings,
        ILogger<ImageVmFactory> logger,
        ProxmoxTemplateRegistry? registry = null,
        IImageTemplateBackend? templates = null
    )
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _backend = backend;
        _settings = settings;
        _logger = logger;
        _registry = registry;
        _templates = templates;
    }

    private bool CanClone => _registry != null && _templates is { IsEnabled: true };

    /// <summary>Whether VMs from this image are clones of an existing template ("Instant").</summary>
    public bool HasInstantTemplate(string extractedFolder) =>
        _registry?.GetTemplateVmId(StorageId(extractedFolder)).HasValue == true;

    public async Task CreateVmAsync(
        ImageVmRequest request,
        Action<string>? onStatus,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        int? templateId = CanClone
            ? await GetOrCreateTemplateAsync(request.ExtractedFolder, onStatus, cancellationToken)
            : null;
        if (templateId.HasValue)
        {
            onStatus?.Invoke("Cloning from template...");
            _logger.LogInformation(
                "Creating VM {VmName} as a clone of template {TemplateId} ({Image})",
                request.VmName,
                templateId.Value,
                StorageId(request.ExtractedFolder)
            );
            await _templates!.CreateVmFromTemplateAsync(
                templateId.Value,
                request,
                onStatus,
                cancellationToken
            );
            return;
        }

        await _backend.ImportVmAsync(
            request.ExtractedFolder,
            _settings.Load().LocalVmPath,
            request.MemoryMb,
            request.CpuCount,
            request.VmName,
            request.SkipDefaultNetwork,
            onStatus,
            cancellationToken
        );
    }

    /// <summary>Deletes the image's template, if it has one; for when the image itself is deleted.</summary>
    public async Task RemoveInstantTemplateAsync(string extractedFolder)
    {
        if (_registry == null)
            return;

        string storageId = StorageId(extractedFolder);
        int? templateId = _registry.GetTemplateVmId(storageId);
        if (templateId.HasValue && _templates != null)
        {
            try
            {
                await _templates.DeleteTemplateAsync(templateId.Value);
            }
            catch (Exception ex)
            {
                // The image goes anyway; a leftover template only costs disk space and can be removed by hand.
                _logger.LogWarning(
                    ex,
                    "Could not delete template {TemplateId} of image {Image}",
                    templateId.Value,
                    storageId
                );
            }
        }

        _registry.Remove(storageId);
    }

    private async Task<int?> GetOrCreateTemplateAsync(
        string extractedFolder,
        Action<string>? onStatus,
        CancellationToken cancellationToken
    )
    {
        string storageId = StorageId(extractedFolder);
        SemaphoreSlim gate = _templateLocks.GetOrAdd(storageId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            int? existing = _registry!.GetTemplateVmId(storageId);
            if (existing.HasValue)
                return existing;

            string? diskPath = Directory
                .GetFiles(extractedFolder, "*.qcow2", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (diskPath == null)
            {
                // The import converts the disk to qcow2 next to the image, so the next VM gets the template.
                _logger.LogInformation(
                    "Image {Image} has no qcow2 disk yet; importing instead of cloning",
                    storageId
                );
                return null;
            }

            onStatus?.Invoke("Creating template (first time, this takes a while)...");
            int templateId = await _templates!.CreateTemplateAsync(
                diskPath,
                onStatus,
                cancellationToken
            );
            _registry.Register(storageId, templateId, 0);
            return templateId;
        }
        finally
        {
            gate.Release();
        }
    }

    private static string StorageId(string extractedFolder) =>
        Path.GetFileName(
            extractedFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        );
}
