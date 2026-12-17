namespace VmManager.Agent.Services.ImageVms;

public interface IImageTemplateBackend
{
    /// <summary>Whether cloning is configured right now (read on every call: settings can change at runtime).</summary>
    bool IsEnabled { get; }

    /// <summary>Imports <paramref name="diskPath"/> into a new template and returns its id.</summary>
    Task<int> CreateTemplateAsync(
        string diskPath,
        Action<string>? onStatus,
        CancellationToken cancellationToken
    );

    /// <summary>Creates <see cref="ImageVmRequest.VmName"/> as a clone of the template.</summary>
    Task CreateVmFromTemplateAsync(
        int templateId,
        ImageVmRequest request,
        Action<string>? onStatus,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes the template (when its image is deleted).</summary>
    Task DeleteTemplateAsync(int templateId);
}
