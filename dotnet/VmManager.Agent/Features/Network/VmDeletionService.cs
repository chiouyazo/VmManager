using VmManager.Agent.Services.Monitoring;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Network;

/// <summary>Deletes a VM and removes every agent-side record that refers to it.</summary>
public sealed class VmDeletionService
{
    private readonly IVmBackend _backend;
    private readonly INetworkService _networkService;
    private readonly IVmTrackingService _tracking;
    private readonly NetworkTrackingService _networkTracking;
    private readonly SettingsService _settings;
    private readonly VmOwnershipService _ownership;
    private readonly VmSharingService _sharing;
    private readonly VmCredentialStore _credentials;
    private readonly VmMetadataStore _metadata;
    private readonly VmStopTracker _stopTracker;
    private readonly VmEventPublisher _events;
    private readonly ILogger<VmDeletionService> _logger;

    public VmDeletionService(
        IVmBackend backend,
        INetworkService networkService,
        IVmTrackingService tracking,
        NetworkTrackingService networkTracking,
        SettingsService settings,
        VmOwnershipService ownership,
        VmSharingService sharing,
        VmCredentialStore credentials,
        VmMetadataStore metadata,
        VmStopTracker stopTracker,
        VmEventPublisher events,
        ILogger<VmDeletionService> logger
    )
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(networkService);
        ArgumentNullException.ThrowIfNull(tracking);
        ArgumentNullException.ThrowIfNull(networkTracking);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(ownership);
        ArgumentNullException.ThrowIfNull(sharing);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(stopTracker);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(logger);
        _backend = backend;
        _networkService = networkService;
        _tracking = tracking;
        _networkTracking = networkTracking;
        _settings = settings;
        _ownership = ownership;
        _sharing = sharing;
        _credentials = credentials;
        _metadata = metadata;
        _stopTracker = stopTracker;
        _events = events;
        _logger = logger;
    }

    public async Task DeleteAsync(string vmName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vmName);

        string owner = _ownership.GetOwner(vmName);
        _stopTracker.RecordStop(vmName);
        await _backend.DeleteVmAsync(vmName);
        await CleanupRecordsAsync(vmName, owner);
    }

    public async Task CleanupRecordsAsync(string vmName, string owner)
    {
        _tracking.UntrackVm(vmName);
        _tracking.RemoveNote(vmName);
        _ownership.RemoveOwner(vmName);
        _sharing.RemoveAllSharesForVm(vmName);
        _credentials.RemoveAllForVm(vmName);
        _metadata.Remove(vmName);

        AppSettings settings = _settings.Load();
        List<string> emptyNetworks = _networkTracking.DecrementReferences(vmName);
        if (settings.AutoCleanupUnusedNetworks)
        {
            foreach (string networkId in emptyNetworks)
            {
                string switchName = "VmMgr-" + networkId;
                try
                {
                    await _networkService.RemoveSwitchAsync(switchName);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean up switch {Switch}", switchName);
                }
                _networkTracking.Remove(networkId);
            }
        }

        _events.VmDeleted(vmName, owner);
    }
}
