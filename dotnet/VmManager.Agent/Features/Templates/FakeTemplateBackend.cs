namespace VmManager.Agent.Features.Templates;

/// <summary>Template support of the Fake backend, used for demos and tests.</summary>
public sealed class FakeTemplateBackend : ITemplateBackend
{
    private readonly FakeVmBackend _backend;
    private int _nextId = 9000;

    public FakeTemplateBackend(FakeVmBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backend = backend;
    }

    public bool IsSupported => true;

    public async Task<int> ConvertVmToTemplateAsync(
        string sourceVmName,
        string templateName,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default
    )
    {
        onStatus?.Invoke("Cloning VM and converting to template...");
        await _backend.DelayAsync(1000, cancellationToken);
        return Interlocked.Increment(ref _nextId);
    }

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
        onStatus?.Invoke("Cloning from template...");
        await _backend.DelayAsync(1500, cancellationToken);
        _backend.AddVm(vmName, memoryMb);
    }

    public Task DeleteTemplateAsync(
        int templateVmId,
        CancellationToken cancellationToken = default
    ) => Task.CompletedTask;
}
