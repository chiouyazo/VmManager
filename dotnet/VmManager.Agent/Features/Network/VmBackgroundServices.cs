using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Network;

/// <summary>Deletes VMs whose TTL (see <see cref="VmMetadata.ExpiresAt"/>) has passed.</summary>
public sealed class VmExpiryService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly VmMetadataStore _metadata;
    private readonly VmDeletionService _deletion;
    private readonly EnvironmentStore _environments;
    private readonly TimeProvider _time;
    private readonly ILogger<VmExpiryService> _logger;

    public VmExpiryService(
        VmMetadataStore metadata,
        VmDeletionService deletion,
        EnvironmentStore environments,
        TimeProvider time,
        ILogger<VmExpiryService> logger
    )
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(deletion);
        ArgumentNullException.ThrowIfNull(environments);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _metadata = metadata;
        _deletion = deletion;
        _environments = environments;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new PeriodicTimer(Interval);
        while (await WaitAsync(timer, stoppingToken))
        {
            try
            {
                await ReapAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "VM expiry pass failed");
            }
        }
    }

    public async Task<int> ReapAsync()
    {
        int deleted = 0;
        foreach (string vmName in _metadata.GetExpired(_time.GetUtcNow().UtcDateTime))
        {
            if (_environments.GetByVmName(vmName) != null)
                continue;

            try
            {
                _logger.LogInformation("VM {VmName} reached its TTL; deleting", vmName);
                await _deletion.DeleteAsync(vmName);
                deleted++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete expired VM {VmName}", vmName);
            }
        }
        return deleted;
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>Polls the backend and publishes VM lifecycle and state events.</summary>
public sealed class VmStateWatcherService : BackgroundService
{
    private readonly IVmBackend _backend;
    private readonly VmEventPublisher _events;
    private readonly IConfiguration _configuration;
    private readonly ILogger<VmStateWatcherService> _logger;

    public VmStateWatcherService(
        IVmBackend backend,
        VmEventPublisher events,
        IConfiguration configuration,
        ILogger<VmStateWatcherService> logger
    )
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(logger);
        _backend = backend;
        _events = events;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int seconds = Math.Max(1, _configuration.GetValue("VmManager:EventPollSeconds", 10));
        using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        bool seeded = false;

        do
        {
            try
            {
                seeded = await PollAsync(seeded);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "VM state poll failed");
            }
        } while (await WaitAsync(timer, stoppingToken));
    }

    internal async Task<bool> PollAsync(bool seeded)
    {
        List<VmInstance> vms = await _backend.GetVmsAsync();
        HashSet<string> present = vms.Select(v => v.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!seeded)
        {
            foreach (VmInstance vm in vms)
                _events.SeedState(vm.Name, vm.State);
            return true;
        }

        foreach (VmInstance vm in vms)
            _events.VmState(vm.Name, vm.State);

        foreach (string known in _events.GetKnownVms().Where(k => !present.Contains(k)))
            _events.VmDeleted(known, "");
        return true;
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
