using System.Security.Claims;
using VmManager.Backends.Shared;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Templates;

public sealed class TemplateException : Exception
{
    public TemplateException(string message, int statusCode)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

/// <summary>Everything needed to create a VM from a template.</summary>
public sealed class TemplateVmSpec
{
    public required VmTemplate Template { get; init; }
    public required string VmName { get; init; }
    public required string Owner { get; init; }
    public string CreatedBy { get; init; } = "";
    public int MemoryMb { get; init; }
    public int CpuCount { get; init; }
    public VmCloneOptions Options { get; init; } = new VmCloneOptions();
    public Dictionary<string, string> Labels { get; init; } = [];
    public int? TtlMinutes { get; init; }
}

public sealed class TemplateService
{
    private readonly ITemplateBackend _backend;
    private readonly VmTemplateStore _store;
    private readonly IBackgroundTaskManager _tasks;
    private readonly SettingsService _settings;
    private readonly IVmTrackingService _tracking;
    private readonly VmOwnershipService _ownership;
    private readonly VmMetadataService _metadata;
    private readonly VmEventPublisher _events;
    private readonly IVmBackend _vmBackend;
    private readonly QuotaService _quota;
    private readonly AuthorizationService _authorization;
    private readonly ILogger<TemplateService> _logger;

    public TemplateService(
        ITemplateBackend backend,
        VmTemplateStore store,
        IBackgroundTaskManager tasks,
        SettingsService settings,
        IVmTrackingService tracking,
        VmOwnershipService ownership,
        VmMetadataService metadata,
        VmEventPublisher events,
        IVmBackend vmBackend,
        QuotaService quota,
        AuthorizationService authorization,
        ILogger<TemplateService> logger
    )
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(tracking);
        ArgumentNullException.ThrowIfNull(ownership);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(vmBackend);
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(logger);
        _backend = backend;
        _store = store;
        _tasks = tasks;
        _settings = settings;
        _tracking = tracking;
        _ownership = ownership;
        _metadata = metadata;
        _events = events;
        _vmBackend = vmBackend;
        _quota = quota;
        _authorization = authorization;
        _logger = logger;
    }

    public bool IsSupported => _backend.IsSupported;

    public List<VmTemplate> List() =>
        _store.LoadAll().OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Finds a template by name (case-insensitive) or VMID.</summary>
    public VmTemplate? Find(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return null;

        List<VmTemplate> all = _store.LoadAll();
        VmTemplate? byName = all.Find(t =>
            string.Equals(t.Name, reference, StringComparison.OrdinalIgnoreCase)
        );
        if (byName != null)
            return byName;
        return int.TryParse(reference, out int id) ? all.Find(t => t.TemplateVmId == id) : null;
    }

    public TaskAccepted CreateTemplate(CreateTemplateRequest request, ClaimsPrincipal caller)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        EnsureSupported();

        string name = (request.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
            throw new TemplateException("Template name must be 1 to 100 characters.", 400);
        if (Find(name) != null)
            throw new TemplateException($"A template named '{name}' already exists.", 409);
        if (string.IsNullOrWhiteSpace(request.SourceVm))
            throw new TemplateException("sourceVm is required.", 400);
        if (!_authorization.IsOwnerOrAdmin(caller, request.SourceVm))
            throw new TemplateException("Only the owner of a VM can turn it into a template.", 403);

        string username = caller.Identity?.Name ?? "";
        AppSettings settings = _settings.Load();
        VmOrigin? origin = _tracking.GetOrigin(request.SourceVm);
        string sourceVm = request.SourceVm;
        string description = request.Description ?? "";

        IBackgroundTask task = _tasks.StartTask(
            $"Creating template {name} from {sourceVm}",
            username,
            async ctx =>
            {
                ctx.ReportProgress(-1, "Cloning VM and converting to template...");
                int templateVmId = await _backend.ConvertVmToTemplateAsync(
                    sourceVm,
                    name,
                    status => ctx.ReportProgress(-1, status),
                    ctx.Token
                );

                _store.Add(
                    new VmTemplate
                    {
                        TemplateVmId = templateVmId,
                        Name = name,
                        Description = description,
                        CreatedBy = username,
                        CreatedAt = DateTime.UtcNow,
                        SourceVmName = sourceVm,
                        MemoryMb = settings.DefaultMemoryMb,
                        CpuCount = settings.DefaultCpuCount,
                        Origin = origin,
                    }
                );
                ctx.ReportProgress(1.0, "Template created");
            }
        );
        return new TaskAccepted { TaskId = task.Id, Name = name };
    }

    public async Task<TaskAccepted> CreateVmAsync(
        string templateReference,
        CreateVmFromTemplateRequest request,
        ClaimsPrincipal caller
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        EnsureSupported();

        VmTemplate template =
            Find(templateReference)
            ?? throw new TemplateException($"Template '{templateReference}' not found.", 404);

        string vmName = (request.Name ?? "").Trim();
        string? nameError = VmNameValidator.GetError(vmName);
        if (nameError != null)
            throw new TemplateException(nameError, 400);

        string username = caller.Identity?.Name ?? "";
        string owner = ResolveOwner(request.Owner, caller);

        List<VmInstance> existing = await _vmBackend.GetVmsAsync();
        if (existing.Any(v => string.Equals(v.Name, vmName, StringComparison.OrdinalIgnoreCase)))
            throw new TemplateException($"A VM named '{vmName}' already exists.", 409);

        QuotaCheckResult quota = await _quota.CheckCanCreateVmAsync(owner);
        if (!quota.Allowed)
            throw new TemplateException(quota.Reason ?? "Quota exceeded.", 403);

        AppSettings settings = _settings.Load();
        TemplateVmSpec spec = new TemplateVmSpec
        {
            Template = template,
            VmName = vmName,
            Owner = owner,
            CreatedBy = username,
            MemoryMb =
                request.MemoryMb
                ?? (template.MemoryMb > 0 ? template.MemoryMb : settings.DefaultMemoryMb),
            CpuCount =
                request.CpuCount
                ?? (template.CpuCount > 0 ? template.CpuCount : settings.DefaultCpuCount),
            Options = new VmCloneOptions
            {
                FullClone = request.FullClone,
                Networks = request.Networks ?? [],
            },
            Labels = new Dictionary<string, string>(
                request.Labels ?? [],
                StringComparer.OrdinalIgnoreCase
            ),
            TtlMinutes = ClampTtl(request.TtlMinutes, caller),
        };
        ValidateSpec(spec, caller);

        IBackgroundTask task = _tasks.StartTask(
            $"Creating VM {vmName} from template {template.Name}",
            username,
            async ctx =>
            {
                await CreateVmCoreAsync(spec, status => ctx.ReportProgress(-1, status), ctx.Token);
                if (request.Start)
                {
                    ctx.ReportProgress(-1, "Starting VM...");
                    await _vmBackend.StartVmAsync(vmName);
                    _events.VmState(vmName, "Running");
                }
                ctx.ReportProgress(1.0, "VM created");
            }
        );
        return new TaskAccepted { TaskId = task.Id, Name = vmName };
    }

    /// <summary>Clones the VM, registers ownership and metadata, and takes the Base snapshot.</summary>
    public async Task CreateVmCoreAsync(
        TemplateVmSpec spec,
        Action<string>? onStatus,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(spec);
        EnsureSupported();

        await _backend.CreateVmFromTemplateAsync(
            spec.Template.TemplateVmId,
            spec.VmName,
            spec.MemoryMb,
            spec.CpuCount,
            spec.Options,
            onStatus,
            cancellationToken
        );

        _tracking.TrackVm(spec.VmName, spec.Template.Origin);
        _ownership.SetOwner(spec.VmName, spec.Owner);

        Dictionary<string, string> labels = new Dictionary<string, string>(
            spec.Labels,
            StringComparer.OrdinalIgnoreCase
        )
        {
            [VmLabels.Template] = spec.Template.Name,
        };
        _metadata.ApplyInitial(spec.VmName, labels, spec.TtlMinutes, spec.CreatedBy);

        onStatus?.Invoke("Creating base snapshot...");
        try
        {
            await _vmBackend.CreateSnapshotAsync(spec.VmName, "Base");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Base snapshot for {VmName} failed", spec.VmName);
        }

        _events.VmCreated(spec.VmName, spec.Owner);
    }

    public async Task<bool> DeleteAsync(
        string reference,
        ClaimsPrincipal caller,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(caller);
        EnsureSupported();
        VmTemplate? template = Find(reference);
        if (template == null)
            return false;

        bool privileged = caller.IsInRole("Admin") || _authorization.IsTrustedService(caller);
        if (
            !privileged
            && !string.Equals(
                template.CreatedBy,
                caller.Identity?.Name,
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new TemplateException("Only the creator of a template can delete it.", 403);

        try
        {
            await _backend.DeleteTemplateAsync(template.TemplateVmId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Backend delete of template {Name} failed; removing entry anyway",
                template.Name
            );
        }
        _store.Remove(template.TemplateVmId);
        return true;
    }

    public string ResolveOwner(string? requested, ClaimsPrincipal caller)
    {
        string username = caller.Identity?.Name ?? "";
        if (
            string.IsNullOrWhiteSpace(requested)
            || string.Equals(requested, username, StringComparison.OrdinalIgnoreCase)
        )
            return username;

        if (caller.IsInRole("Admin") || _authorization.IsTrustedService(caller))
            return requested.Trim();

        throw new TemplateException("You are not allowed to set another owner.", 403);
    }

    private void ValidateSpec(TemplateVmSpec spec, ClaimsPrincipal caller)
    {
        bool privileged = caller.IsInRole("Admin") || _authorization.IsTrustedService(caller);
        if (!privileged && spec.Labels.Keys.Any(VmLabels.IsSystem))
            throw new TemplateException(
                $"Label keys starting with '{VmLabels.SystemPrefix}' are reserved.",
                400
            );
        if (spec.TtlMinutes is <= 0)
            throw new TemplateException("ttlMinutes must be positive.", 400);
        if (spec.MemoryMb <= 0 || spec.CpuCount <= 0)
            throw new TemplateException("memoryMb and cpuCount must be positive.", 400);

        AppSettings settings = _settings.Load();
        SecuritySettings security = settings.EffectiveSecurity;
        if (!privileged)
        {
            if (security.MaxVmMemoryMb > 0 && spec.MemoryMb > security.MaxVmMemoryMb)
                throw new TemplateException(
                    $"memoryMb may not exceed {security.MaxVmMemoryMb}.",
                    400
                );
            if (security.MaxVmCpuCount > 0 && spec.CpuCount > security.MaxVmCpuCount)
                throw new TemplateException(
                    $"cpuCount may not exceed {security.MaxVmCpuCount}.",
                    400
                );
        }

        string? networkError = NetworkSpecValidator.ValidatePolicy(
            spec.Options.Networks,
            security,
            settings.Proxmox?.DefaultBridge ?? "vmbr0",
            caller.IsInRole("Admin")
        );
        if (networkError != null)
            throw new TemplateException(networkError, 400);
    }

    private int? ClampTtl(int? requested, ClaimsPrincipal caller)
    {
        if (requested is not > 0)
            return requested;
        bool privileged = caller.IsInRole("Admin") || _authorization.IsTrustedService(caller);
        return privileged
            ? requested
            : Math.Min(requested.Value, _metadata.EffectiveMaxVmTtl(false));
    }

    private void EnsureSupported()
    {
        if (!_backend.IsSupported)
            throw new TemplateException(
                "Templates are only supported on the Proxmox backend.",
                501
            );
    }
}
