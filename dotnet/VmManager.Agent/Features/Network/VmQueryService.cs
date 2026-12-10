using System.Security.Claims;

namespace VmManager.Agent.Features.Network;

public sealed class VmQuery
{
    public List<string> Labels { get; set; } = [];
    public string? Owner { get; set; }
    public string? State { get; set; }
    public string? Name { get; set; }
}

/// <summary>Builds the caller-visible, enriched VM list used by the REST API.</summary>
public sealed class VmQueryService
{
    private readonly IVmBackend _backend;
    private readonly IVmTrackingService _tracking;
    private readonly VmOwnershipService _ownership;
    private readonly VmSharingService _sharing;
    private readonly AuthorizationService _authorization;
    private readonly VmMetadataStore _metadata;
    private readonly ILogger<VmQueryService> _logger;

    public VmQueryService(
        IVmBackend backend,
        IVmTrackingService tracking,
        VmOwnershipService ownership,
        VmSharingService sharing,
        AuthorizationService authorization,
        VmMetadataStore metadata,
        ILogger<VmQueryService> logger
    )
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(tracking);
        ArgumentNullException.ThrowIfNull(ownership);
        ArgumentNullException.ThrowIfNull(sharing);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(logger);
        _backend = backend;
        _tracking = tracking;
        _ownership = ownership;
        _sharing = sharing;
        _authorization = authorization;
        _metadata = metadata;
        _logger = logger;
    }

    public async Task<List<VmInstance>> QueryAsync(ClaimsPrincipal user, VmQuery? query = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        VmLabelFilter filter = VmLabelFilter.Parse(query?.Labels);

        List<VmInstance> all = [];
        try
        {
            all.AddRange(await _backend.GetVmsAsync());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load VMs");
        }

        Dictionary<string, VmOrigin?> managed = _tracking.LoadAll();
        Dictionary<string, string> notes = _tracking.LoadNotes();
        Dictionary<string, VmMetadata> metadata = _metadata.GetAll();
        string currentUser = user.Identity?.Name ?? "";
        bool privileged = user.IsInRole("Admin");

        List<VmInstance> result = [];
        foreach (VmInstance vm in all)
        {
            if (!_authorization.CanViewVm(user, vm.Name))
                continue;

            Enrich(vm, managed, notes, metadata, currentUser, privileged, user);

            if (!filter.IsEmpty && !filter.Matches(vm.Labels))
                continue;
            if (
                !string.IsNullOrEmpty(query?.Owner)
                && !string.Equals(vm.Owner, query.Owner, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            if (
                !string.IsNullOrEmpty(query?.State)
                && !string.Equals(vm.State, query.State, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            if (
                !string.IsNullOrEmpty(query?.Name)
                && !vm.Name.Contains(query.Name, StringComparison.OrdinalIgnoreCase)
            )
                continue;

            result.Add(vm);
        }
        return result;
    }

    public async Task<VmInstance?> GetAsync(ClaimsPrincipal user, string vmName)
    {
        ArgumentNullException.ThrowIfNull(user);
        List<VmInstance> visible = await QueryAsync(user, new VmQuery());
        return visible.FirstOrDefault(v =>
            string.Equals(v.Name, vmName, StringComparison.OrdinalIgnoreCase)
        );
    }

    private void Enrich(
        VmInstance vm,
        Dictionary<string, VmOrigin?> managed,
        Dictionary<string, string> notes,
        Dictionary<string, VmMetadata> metadata,
        string currentUser,
        bool admin,
        ClaimsPrincipal user
    )
    {
        if (notes.TryGetValue(vm.Name, out string? note))
            vm.Notes = note;
        vm.IsManaged = managed.ContainsKey(vm.Name);
        if (managed.TryGetValue(vm.Name, out VmOrigin? origin))
            vm.Origin = origin;

        vm.Owner = _ownership.GetOwner(vm.Name);
        List<VmShareEntry> shares = _sharing.GetSharesForVm(vm.Name);
        vm.SharedWith = shares.Select(s => s.SharedWithUsername).ToList();

        if (metadata.TryGetValue(vm.Name, out VmMetadata? meta))
        {
            vm.Labels = meta.Labels;
            vm.ExpiresAt = meta.ExpiresAt;
            vm.Endpoints = meta.Endpoints;
        }

        if (
            admin
            || _authorization.IsTrustedService(user)
            || string.Equals(vm.Owner, currentUser, StringComparison.OrdinalIgnoreCase)
        )
        {
            vm.EffectivePermissions =
            [
                .. Permission.All.Where(p => _authorization.HasPermission(user, p)),
            ];
            return;
        }

        VmShareEntry? myShare = shares.FirstOrDefault(s =>
            string.Equals(s.SharedWithUsername, currentUser, StringComparison.OrdinalIgnoreCase)
        );
        if (myShare != null)
            vm.EffectivePermissions = myShare.GrantedPermissions;
    }
}
