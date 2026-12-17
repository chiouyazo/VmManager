using System.Security.Claims;
using VmManager.Agent.Services.ImageVms;
using VmManager.Backends.Shared;
using VmManager.Catalog.Shared;
using VmManager.Contracts.Models;

namespace VmManager.Agent.Services;

public enum EnvironmentAccess
{
    Allowed,
    NotFound,
    Forbidden,
}

public class EnvironmentService
{
    public const int DefaultTtlMinutes = 1440;
    public const int MaxTtlMinutes = 4320;
    private const int FailedDebugTtlMinutes = 120;
    public const string ReadySnapshotName = "ready";

    private static readonly SemaphoreSlim ImportGate = new SemaphoreSlim(1, 1);

    private readonly IVmBackend _backend;
    private readonly IVmIpResolver _ipResolver;
    private readonly IBackgroundTaskManager _tasks;
    private readonly SettingsService _settings;
    private readonly IVmTrackingService _vmTracking;
    private readonly ILocalImageMetadataService _localImages;
    private readonly VmOwnershipService _ownership;
    private readonly EnvironmentStore _store;
    private readonly EnvironmentAccessService _access;
    private readonly EnvironmentProvisioner _provisioner;
    private readonly QuotaService _quota;
    private readonly EmailService _email;
    private readonly UserService _users;
    private readonly EnvironmentRequestStore _requests;
    private readonly VmEventPublisher _events;
    private readonly VmDeletionService _vmDeletion;
    private readonly TemplateService _templates;
    private readonly VmMetadataService _vmMetadata;
    private readonly AuthorizationService _authorization;
    private readonly ILogger<EnvironmentService> _logger;
    private readonly ImageVmFactory _imageVms;

    public EnvironmentService(
        IVmBackend backend,
        IVmIpResolver ipResolver,
        IBackgroundTaskManager tasks,
        SettingsService settings,
        IVmTrackingService vmTracking,
        ILocalImageMetadataService localImages,
        VmOwnershipService ownership,
        EnvironmentStore store,
        EnvironmentAccessService access,
        EnvironmentProvisioner provisioner,
        QuotaService quota,
        EmailService email,
        UserService users,
        EnvironmentRequestStore requests,
        VmEventPublisher events,
        VmDeletionService vmDeletion,
        TemplateService templates,
        VmMetadataService vmMetadata,
        AuthorizationService authorization,
        ImageVmFactory imageVms,
        ILogger<EnvironmentService> logger
    )
    {
        ArgumentNullException.ThrowIfNull(imageVms);
        _imageVms = imageVms;
        _backend = backend;
        _ipResolver = ipResolver;
        _tasks = tasks;
        _settings = settings;
        _vmTracking = vmTracking;
        _localImages = localImages;
        _ownership = ownership;
        _store = store;
        _access = access;
        _provisioner = provisioner;
        _quota = quota;
        _email = email;
        _users = users;
        _requests = requests;
        _events = events;
        _vmDeletion = vmDeletion;
        _templates = templates;
        _vmMetadata = vmMetadata;
        _authorization = authorization;
        _logger = logger;
    }

    public async Task<List<EnvironmentView>> ListAsync()
    {
        List<EnvironmentView> views = new List<EnvironmentView>();
        foreach (EnvironmentMetadata env in _store.GetAll())
            views.Add(await ToViewAsync(env, resolveIp: false));
        return views.OrderByDescending(v => v.CreatedAt).ToList();
    }

    /// <summary>Environments the caller may see: all for admins, otherwise own, created or shared ones.</summary>
    public async Task<List<EnvironmentView>> ListAsync(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        List<EnvironmentView> views = new List<EnvironmentView>();
        foreach (EnvironmentMetadata env in _store.GetAll())
        {
            if (_authorization.CanViewEnvironment(user, env))
                views.Add(await ToViewAsync(env, resolveIp: false));
        }
        return views.OrderByDescending(v => v.CreatedAt).ToList();
    }

    public async Task<EnvironmentView?> GetAsync(string key)
    {
        EnvironmentMetadata? env = _store.Get(key);
        return env == null ? null : await ToViewAsync(env, resolveIp: true);
    }

    public EnvironmentAccess Check(
        string key,
        ClaimsPrincipal user,
        bool manage,
        out EnvironmentMetadata? env
    )
    {
        ArgumentNullException.ThrowIfNull(user);
        env = _store.Get(key);
        if (env == null || !_authorization.CanViewEnvironment(user, env))
        {
            env = null;
            return EnvironmentAccess.NotFound;
        }
        return manage && !_authorization.CanManageEnvironment(user, env)
            ? EnvironmentAccess.Forbidden
            : EnvironmentAccess.Allowed;
    }

    public async Task<EnvironmentView?> GetViewAsync(EnvironmentMetadata env)
    {
        ArgumentNullException.ThrowIfNull(env);
        return await ToViewAsync(env, resolveIp: true);
    }

    public string? GetLogText(string key)
    {
        EnvironmentMetadata? env = _store.Get(key);
        if (env == null)
            return null;
        if (env.ProvisionLogPath != null && File.Exists(env.ProvisionLogPath))
            return File.ReadAllText(env.ProvisionLogPath);
        return env.Status == EnvironmentStatus.Failed && !string.IsNullOrWhiteSpace(env.LastError)
            ? env.LastError
            : null;
    }

    /// <summary>Provisions on behalf of an API caller, enforcing owner and replace rules.</summary>
    public async Task<ProvisionOutcome> ProvisionAsync(
        EnvironmentProvisionRequest request,
        ClaimsPrincipal user
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(user);

        string caller = user.Identity?.Name ?? "";
        bool privileged = user.IsInRole("Admin") || _authorization.IsTrustedService(user);

        if (
            !string.IsNullOrWhiteSpace(request.Owner)
            && !string.Equals(request.Owner.Trim(), caller, StringComparison.OrdinalIgnoreCase)
            && !privileged
        )
            return new ProvisionOutcome(
                ProvisionStatus.Forbidden,
                request.Key,
                Message: "You are not allowed to set another owner."
            );

        EnvironmentMetadata? existing = string.IsNullOrWhiteSpace(request.Key)
            ? null
            : _store.Get(request.Key);
        if (existing != null && !_authorization.CanManageEnvironment(user, existing))
            return new ProvisionOutcome(
                ProvisionStatus.Forbidden,
                request.Key,
                Message: $"Environment '{request.Key}' belongs to someone else."
            );

        if (!privileged && request.Labels != null)
        {
            foreach (string key in request.Labels.Keys.Where(VmLabels.IsSystem).ToList())
                request.Labels.Remove(key);
        }

        AppSettings limits = _settings.Load();
        SecuritySettings security = limits.EffectiveSecurity;
        string? networkError = NetworkSpecValidator.ValidatePolicy(
            request.Networks,
            security,
            limits.Proxmox?.DefaultBridge ?? "vmbr0",
            user.IsInRole("Admin")
        );
        if (networkError != null)
            return new ProvisionOutcome(
                ProvisionStatus.BadRequest,
                request.Key,
                Message: networkError
            );
        if (
            !privileged
            && (
                (security.MaxVmMemoryMb > 0 && request.MemoryMb > security.MaxVmMemoryMb)
                || (security.MaxVmCpuCount > 0 && request.CpuCount > security.MaxVmCpuCount)
            )
        )
            return new ProvisionOutcome(
                ProvisionStatus.BadRequest,
                request.Key,
                Message: $"memoryMb may not exceed {security.MaxVmMemoryMb} and cpuCount may not exceed {security.MaxVmCpuCount}."
            );

        return await ProvisionAsync(request, caller);
    }

    public async Task<ProvisionOutcome> ProvisionAsync(
        EnvironmentProvisionRequest request,
        string caller
    )
    {
        if (string.IsNullOrWhiteSpace(request.Key))
            return new ProvisionOutcome(
                ProvisionStatus.BadRequest,
                "",
                Message: "Key is required."
            );

        request.Provision ??= new EnvironmentProvisionSpec();
        string owner = string.IsNullOrWhiteSpace(request.Owner) ? caller : request.Owner.Trim();

        EnvironmentMetadata? existing = _store.Get(request.Key);
        if (existing != null)
        {
            switch (request.IfExists)
            {
                case EnvironmentExistsBehavior.Reuse:
                    return new ProvisionOutcome(ProvisionStatus.Reused, existing.Key);
                case EnvironmentExistsBehavior.Fail:
                    return new ProvisionOutcome(
                        ProvisionStatus.Conflict,
                        request.Key,
                        Message: $"Environment '{request.Key}' already exists."
                    );
            }
        }

        ProvisionOutcome? collision = await CheckVmNameCollisionAsync(
            request.Key,
            SanitizeVmName(request.Key),
            existing
        );
        if (collision != null)
            return collision;

        if (existing == null)
        {
            QuotaCheckResult quota = await _quota.CheckCanCreateVmAsync(owner);
            if (!quota.Allowed)
                return new ProvisionOutcome(
                    ProvisionStatus.BadRequest,
                    request.Key,
                    Message: quota.Reason
                );
        }

        AppSettings settings = _settings.Load();
        string vmName = SanitizeVmName(request.Key);

        string? extractedFolder = null;
        if (!string.IsNullOrWhiteSpace(request.Template))
        {
            if (!_templates.IsSupported)
                return new ProvisionOutcome(
                    ProvisionStatus.BadRequest,
                    request.Key,
                    Message: "Templates are only supported on the Proxmox backend."
                );
            if (_templates.Find(request.Template) == null)
                return new ProvisionOutcome(
                    ProvisionStatus.BadRequest,
                    request.Key,
                    Message: $"Template '{request.Template}' not found."
                );
        }
        else
        {
            extractedFolder = ResolveExtractedFolder(settings, request.Image, request.Version);
            if (extractedFolder == null)
                return new ProvisionOutcome(
                    ProvisionStatus.BadRequest,
                    request.Key,
                    Message: $"No locally extracted image matches '{request.Image}'"
                        + (
                            string.IsNullOrEmpty(request.Version)
                                ? ""
                                : $" version '{request.Version}'"
                        )
                        + ". Import it first."
                );
        }

        int ttl =
            request.TtlMinutes <= 0
                ? EffectiveDefaultTtl(settings)
                : Math.Min(request.TtlMinutes, EffectiveMaxTtl(settings));

        EnvironmentMetadata env =
            existing
            ?? new EnvironmentMetadata
            {
                Key = request.Key,
                VmName = vmName,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = caller,
            };
        env.VmName = vmName;
        env.Owner = owner;
        env.Labels = request.Labels ?? new Dictionary<string, string>();
        env.AccessEmails = request.AccessEmails ?? [];
        env.Template = string.IsNullOrWhiteSpace(request.Template) ? null : request.Template;
        env.ShellProfiles = request.ShellProfiles ?? [];
        env.Status = EnvironmentStatus.Provisioning;
        env.LastError = null;
        env.ReadyAt = null;
        _store.Upsert(env);
        _requests.Save(env.Key, request);
        _events.EnvironmentStatus(env);

        IBackgroundTask task = _tasks.StartTask(
            TaskTitle(request.Key),
            owner,
            ct => ProvisionWorkAsync(ct, env, request, settings, extractedFolder, ttl)
        );

        return new ProvisionOutcome(ProvisionStatus.Accepted, request.Key, task.Id);
    }

    private async Task<ProvisionOutcome?> CheckVmNameCollisionAsync(
        string key,
        string vmName,
        EnvironmentMetadata? existing
    )
    {
        EnvironmentMetadata? holder = _store.GetByVmName(vmName);
        if (holder != null && !string.Equals(holder.Key, key, StringComparison.OrdinalIgnoreCase))
            return new ProvisionOutcome(
                ProvisionStatus.Conflict,
                key,
                Message: $"The VM name '{vmName}' derived from key '{key}' is already used by another environment."
            );

        bool ownVm =
            existing != null
            && string.Equals(existing.VmName, vmName, StringComparison.OrdinalIgnoreCase);
        if (ownVm)
            return null;

        List<VmInstance> vms = await _backend.GetVmsAsync();
        if (vms.Any(v => string.Equals(v.Name, vmName, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogWarning(
                "Refusing to provision environment {Key}: VM {VmName} exists and is not part of it",
                key,
                vmName
            );
            return new ProvisionOutcome(
                ProvisionStatus.Conflict,
                key,
                Message: $"A VM named '{vmName}' already exists and does not belong to this environment."
            );
        }
        return null;
    }

    /// <summary>Restarts an interrupted or failed provisioning from the stored request.</summary>
    public async Task<ProvisionOutcome> ResumeAsync(string key)
    {
        EnvironmentMetadata? env = _store.Get(key);
        if (env == null)
            return new ProvisionOutcome(
                ProvisionStatus.BadRequest,
                key,
                Message: "Unknown environment."
            );
        if (env.Status is EnvironmentStatus.Ready or EnvironmentStatus.Expiring)
            return new ProvisionOutcome(
                ProvisionStatus.Conflict,
                key,
                Message: "Environment is already ready."
            );
        if (IsTaskRunning(key))
            return new ProvisionOutcome(
                ProvisionStatus.Conflict,
                key,
                Message: "Provisioning is still running."
            );

        EnvironmentProvisionRequest? request = _requests.Load(key);
        if (request == null)
            return new ProvisionOutcome(
                ProvisionStatus.Conflict,
                key,
                Message: "The original provisioning request is no longer available."
            );

        request.IfExists = EnvironmentExistsBehavior.Replace;
        request.Owner = env.Owner;
        return await ProvisionAsync(request, env.CreatedBy.Length > 0 ? env.CreatedBy : env.Owner);
    }

    /// <summary>Restores the "ready" snapshot of an environment and starts the VM again.</summary>
    public async Task<ProvisionOutcome> ResetAsync(string key)
    {
        EnvironmentMetadata? env = _store.Get(key);
        if (env == null)
            return new ProvisionOutcome(
                ProvisionStatus.BadRequest,
                key,
                Message: "Unknown environment."
            );
        if (env.Status is EnvironmentStatus.Provisioning or EnvironmentStatus.Resetting)
            return new ProvisionOutcome(
                ProvisionStatus.Conflict,
                key,
                Message: "Environment is busy."
            );

        List<VmSnapshot> snapshots = await _backend.GetSnapshotsAsync(env.VmName);
        VmSnapshot? ready = snapshots.Find(s =>
            string.Equals(s.Name, ReadySnapshotName, StringComparison.OrdinalIgnoreCase)
        );
        if (ready == null)
            return new ProvisionOutcome(
                ProvisionStatus.Conflict,
                key,
                Message: "The environment has no 'ready' snapshot to reset to."
            );

        EnvironmentStatus previous = env.Status;
        env.Status = EnvironmentStatus.Resetting;
        env.LastError = null;
        _store.Upsert(env);
        _events.EnvironmentStatus(env);

        IBackgroundTask task = _tasks.StartTask(
            $"Resetting environment {key}",
            env.Owner,
            async ctx =>
            {
                try
                {
                    ctx.ReportProgress(0.1, "Restoring ready snapshot...");
                    await _backend.RestoreSnapshotAsync(env.VmName, ready.Id);
                    _events.VmState(env.VmName, "Off");

                    ctx.ReportProgress(0.5, "Starting VM...");
                    await _backend.StartVmAsync(env.VmName);
                    _events.VmState(env.VmName, "Running");

                    ctx.ReportProgress(0.7, "Waiting for VM IP...");
                    await WaitForIpAsync(env.VmName, TimeSpan.FromMinutes(5), ctx.Token);

                    env.Status =
                        previous == EnvironmentStatus.Failed ? EnvironmentStatus.Ready
                        : previous == EnvironmentStatus.Expiring ? EnvironmentStatus.Ready
                        : previous;
                    env.ReadyAt = DateTime.UtcNow;
                    _store.Upsert(env);
                    _events.EnvironmentStatus(env, "Reset complete");
                    ctx.ReportProgress(1.0, "Ready");
                }
                catch (Exception ex)
                {
                    env.Status = EnvironmentStatus.Failed;
                    env.LastError = "Reset failed: " + ex.Message;
                    _store.Upsert(env);
                    _events.EnvironmentStatus(env);
                    throw;
                }
            }
        );

        return new ProvisionOutcome(ProvisionStatus.Accepted, key, task.Id);
    }

    /// <summary>
    /// Waits until the environment is Ready (or Expiring) or Failed. Returns null if it does not exist.
    /// The returned view still shows Provisioning when the timeout elapsed first.
    /// </summary>
    public async Task<EnvironmentView?> WaitAsync(
        string key,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            EnvironmentMetadata? env = _store.Get(key);
            if (env == null)
                return null;
            if (
                env.Status
                is EnvironmentStatus.Ready
                    or EnvironmentStatus.Expiring
                    or EnvironmentStatus.Failed
            )
                return await ToViewAsync(env, resolveIp: true);

            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return await ToViewAsync(env, resolveIp: false);

            await _events.Bus.WaitForAsync(
                e => string.Equals(e.EnvironmentKey, key, StringComparison.OrdinalIgnoreCase),
                remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2),
                cancellationToken
            );
        }
    }

    public async Task<bool> DeleteAsync(string key)
    {
        EnvironmentMetadata? env = _store.Get(key);
        if (env == null)
            return false;
        await TeardownAsync(env);
        return true;
    }

    public DateTime? Extend(string key, int minutes)
    {
        EnvironmentMetadata? env = _store.Get(key);
        if (env == null)
            return null;

        DateTime from = env.ExpiresAt is { } e && e > DateTime.UtcNow ? e : DateTime.UtcNow;
        DateTime maxAllowed = DateTime.UtcNow.AddMinutes(EffectiveMaxTtl(_settings.Load()));
        DateTime candidate = from.AddMinutes(Math.Max(1, minutes));
        env.ExpiresAt = candidate > maxAllowed ? maxAllowed : candidate;
        if (env.Status == EnvironmentStatus.Expiring)
        {
            env.Status = EnvironmentStatus.Ready;
            _events.EnvironmentStatus(env);
        }
        _store.Upsert(env);
        return env.ExpiresAt;
    }

    public static string TaskTitle(string key) => $"Provisioning environment {key}";

    public bool IsTaskRunning(string key) =>
        _tasks.Tasks.Any(t =>
            t.Title == TaskTitle(key) && !t.IsComplete && !t.IsFailed && !t.IsCancelled
        );

    private static int EffectiveDefaultTtl(AppSettings s) =>
        s.DefaultEnvTtlMinutes > 0 ? s.DefaultEnvTtlMinutes : DefaultTtlMinutes;

    private static int EffectiveMaxTtl(AppSettings s) =>
        s.MaxEnvTtlMinutes > 0 ? s.MaxEnvTtlMinutes : MaxTtlMinutes;

    public async Task<int> CleanupAsync(int warnLeadMinutes)
    {
        DateTime now = DateTime.UtcNow;
        int deleted = 0;

        HashSet<string>? liveVmNames = await TryGetLiveVmNamesAsync();

        foreach (EnvironmentMetadata env in _store.GetAll())
        {
            if (
                liveVmNames != null
                && env.Status != EnvironmentStatus.Provisioning
                && !liveVmNames.Contains(env.VmName)
            )
            {
                _logger.LogInformation("Reconciling orphaned environment {Key} (VM gone)", env.Key);
                _access.RevokeAccess(env.VmName);
                _ownership.RemoveOwner(env.VmName);
                _requests.Remove(env.Key);
                _store.Remove(env.Key);
                _events.EnvironmentDeleted(env);
                continue;
            }

            if (env.ExpiresAt is not { } expiresAt)
                continue;

            if (now >= expiresAt)
            {
                _logger.LogInformation("Environment {Key} expired; deleting", env.Key);
                await TeardownAsync(env);
                deleted++;
                _ = SendOwnerMailAsync(
                    env,
                    $"Test environment '{env.Key}' was removed",
                    $"<p>Environment <b>{PublicUrl.Encode(env.Key)}</b> reached its expiry and has been deleted.</p>"
                );
            }
            else if (
                env.Status == EnvironmentStatus.Ready
                && now >= expiresAt.AddMinutes(-Math.Max(1, warnLeadMinutes))
            )
            {
                env.Status = EnvironmentStatus.Expiring;
                _store.Upsert(env);
                _events.EnvironmentStatus(env);
                _ = SendOwnerMailAsync(
                    env,
                    $"Test environment '{env.Key}' expires soon",
                    $"<p>Environment <b>{PublicUrl.Encode(env.Key)}</b> expires at {expiresAt:u}. Extend it from the Test Environments page if you still need it.</p>"
                );
            }
        }

        return deleted;
    }

    /// <summary>Handles environments left in Provisioning/Resetting by a previous agent run.</summary>
    public async Task<int> RecoverInterruptedAsync()
    {
        AppSettings settings = _settings.Load();
        string mode = settings.EnvRecoveryMode ?? "MarkFailed";
        int handled = 0;

        foreach (EnvironmentMetadata env in _store.GetAll())
        {
            if (env.Status is not (EnvironmentStatus.Provisioning or EnvironmentStatus.Resetting))
                continue;
            if (IsTaskRunning(env.Key))
                continue;

            handled++;
            if (string.Equals(mode, "Cleanup", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Cleaning up interrupted environment {Key}", env.Key);
                await TeardownAsync(env);
            }
            else if (
                string.Equals(mode, "Resume", StringComparison.OrdinalIgnoreCase)
                && _requests.Load(env.Key) != null
            )
            {
                _logger.LogInformation("Resuming interrupted environment {Key}", env.Key);
                await ResumeAsync(env.Key);
            }
            else
            {
                _logger.LogWarning(
                    "Environment {Key} was interrupted by an agent restart",
                    env.Key
                );
                env.Status = EnvironmentStatus.Failed;
                env.LastError = "Provisioning was interrupted by an agent restart.";
                env.ExpiresAt = DateTime.UtcNow.AddMinutes(FailedDebugTtlMinutes);
                _store.Upsert(env);
                _events.EnvironmentStatus(env);
            }
        }
        return handled;
    }

    private async Task<HashSet<string>?> TryGetLiveVmNamesAsync()
    {
        try
        {
            List<VmInstance> vms = await _backend.GetVmsAsync();
            return vms.Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not list VMs for orphan reconcile; skipping this pass");
            return null;
        }
    }

    private async Task ProvisionWorkAsync(
        BackgroundTaskContext ctx,
        EnvironmentMetadata env,
        EnvironmentProvisionRequest request,
        AppSettings settings,
        string? extractedFolder,
        int ttl
    )
    {
        string vmName = env.VmName;
        try
        {
            if (request.IfExists == EnvironmentExistsBehavior.Replace)
            {
                ctx.ReportProgress(0.02, "Removing previous environment...");
                await TryDeleteVmAsync(vmName);
                _access.RevokeAccess(vmName);
            }

            Dictionary<string, string> vmLabels = BuildVmLabels(env, request);

            if (extractedFolder == null)
            {
                VmTemplate template =
                    _templates.Find(request.Template)
                    ?? throw new InvalidOperationException(
                        $"Template '{request.Template}' not found."
                    );
                ctx.ReportProgress(0.05, "Cloning from template...");
                await ImportGate.WaitAsync(ctx.Token);
                try
                {
                    await _templates.CreateVmCoreAsync(
                        new TemplateVmSpec
                        {
                            Template = template,
                            VmName = vmName,
                            Owner = env.Owner,
                            CreatedBy = env.CreatedBy,
                            MemoryMb = request.MemoryMb,
                            CpuCount = request.CpuCount,
                            Options = new VmCloneOptions
                            {
                                FullClone = request.FullClone,
                                Networks = request.Networks ?? [],
                            },
                            Labels = vmLabels,
                        },
                        s => ctx.ReportProgress(-1, s),
                        ctx.Token
                    );
                }
                finally
                {
                    ImportGate.Release();
                }
            }
            else
            {
                ctx.ReportProgress(0.05, "Creating VM from image...");
                await ImportGate.WaitAsync(ctx.Token);
                try
                {
                    await _imageVms.CreateVmAsync(
                        new ImageVmRequest(
                            extractedFolder,
                            vmName,
                            request.MemoryMb,
                            request.CpuCount
                        )
                        {
                            FullClone = request.FullClone,
                            Networks = request.Networks,
                        },
                        s => ctx.ReportProgress(-1, s),
                        ctx.Token
                    );
                }
                finally
                {
                    ImportGate.Release();
                }
                _vmTracking.TrackVm(vmName, null);
                _ownership.SetOwner(vmName, env.Owner);
                _vmMetadata.ApplyInitial(vmName, vmLabels, null, env.CreatedBy);
                _events.VmCreated(vmName, env.Owner);
            }

            ctx.ReportProgress(0.3, "Starting VM...");
            await _backend.StartVmAsync(vmName);
            _events.VmState(vmName, "Running");

            ctx.ReportProgress(0.35, "Waiting for VM IP...");
            string ip = await WaitForIpAsync(vmName, TimeSpan.FromMinutes(5), ctx.Token);

            ctx.ReportProgress(0.5, "Waiting for guest control channel...");
            await _provisioner.WaitForGuestAsync(
                vmName,
                ip,
                settings,
                TimeSpan.FromMinutes(3),
                ctx.Token
            );

            if (extractedFolder == null)
            {
                ctx.ReportProgress(0.55, "Setting computer name...");
                await _provisioner.EnsureComputerNameAsync(vmName, ip, settings, ctx.Token);
            }

            ctx.ReportProgress(0.6, "Running provisioning...");
            ProvisionResult result = await _provisioner.RunAsync(
                ip,
                settings.DefaultVmUsername,
                settings.DefaultVmPassword,
                request.Provision,
                ctx.Log,
                ctx.Token
            );
            env.ProvisionLogPath = WriteProvisionLog(settings, env.Key, result.Output);

            if (!result.Success)
            {
                await HandleFailureAsync(
                    ctx,
                    env,
                    request,
                    $"Provisioning failed (exit {result.ExitCode}){ErrorSummary(result.Output)}. See provision log."
                );
                throw new InvalidOperationException(env.LastError);
            }

            ctx.ReportProgress(0.88, "Flushing guest file system...");
            await _provisioner.FlushFileSystemAsync(vmName, ip, settings, ctx.Token);
            ctx.ReportProgress(0.9, "Creating ready snapshot...");
            await TryCreateSnapshotAsync(vmName, ReadySnapshotName);

            ctx.ReportProgress(0.94, "Granting access...");
            await _access.GrantAccessAsync(vmName, env.Owner, env.AccessEmails);

            env.Status = EnvironmentStatus.Ready;
            env.ReadyAt = DateTime.UtcNow;
            env.ExpiresAt = DateTime.UtcNow.AddMinutes(ttl);
            env.LastError = null;
            _store.Upsert(env);
            _requests.Remove(env.Key);
            _events.EnvironmentStatus(env);

            ctx.ReportProgress(1.0, "Ready");
            _ = SendOwnerMailAsync(env, $"Test environment '{env.Key}' is ready", ReadyBody(env));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
            when (ex is not InvalidOperationException || env.Status != EnvironmentStatus.Failed)
        {
            _logger.LogError(ex, "Environment provisioning failed for {Key}", env.Key);
            await HandleFailureAsync(ctx, env, request, ex.Message);
            throw;
        }
    }

    private static Dictionary<string, string> BuildVmLabels(
        EnvironmentMetadata env,
        EnvironmentProvisionRequest request
    )
    {
        Dictionary<string, string> labels = new Dictionary<string, string>(
            env.Labels,
            StringComparer.OrdinalIgnoreCase
        )
        {
            [VmLabels.Environment] = env.Key,
        };
        if (request.ShellProfiles is { Count: > 0 })
            labels[VmLabels.Profiles] = string.Join(",", request.ShellProfiles);
        return labels;
    }

    private async Task HandleFailureAsync(
        BackgroundTaskContext ctx,
        EnvironmentMetadata env,
        EnvironmentProvisionRequest request,
        string error
    )
    {
        env.Status = EnvironmentStatus.Failed;
        env.LastError = error;

        if (request.Provision.OnFailure == ProvisionFailureBehavior.Destroy)
        {
            ctx.Log("OnFailure=Destroy: tearing down environment.");
            await TryDeleteVmAsync(env.VmName);
            _access.RevokeAccess(env.VmName);
            _requests.Remove(env.Key);
            _store.Remove(env.Key);
            _events.EnvironmentStatus(env);
            _events.EnvironmentDeleted(env);
        }
        else
        {
            env.ExpiresAt = DateTime.UtcNow.AddMinutes(FailedDebugTtlMinutes);
            _store.Upsert(env);
            _events.EnvironmentStatus(env);
        }

        _ = SendOwnerMailAsync(
            env,
            $"Test environment '{env.Key}' failed",
            $"<h2>Provisioning failed</h2><p>{System.Net.WebUtility.HtmlEncode(error)}</p>"
        );
    }

    private async Task TeardownAsync(EnvironmentMetadata env)
    {
        await TryDeleteVmAsync(env.VmName);
        _access.RevokeAccess(env.VmName);
        await _vmDeletion.CleanupRecordsAsync(env.VmName, env.Owner);
        _requests.Remove(env.Key);
        _store.Remove(env.Key);
        _events.EnvironmentDeleted(env);
    }

    private async Task<string> WaitForIpAsync(string vmName, TimeSpan timeout, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            string? ip = await _ipResolver.ResolveIpAsync(vmName, ct);
            if (!string.IsNullOrWhiteSpace(ip))
                return ip;
            await Task.Delay(5000, ct);
        }
        throw new TimeoutException(
            $"VM {vmName} did not report an IP within {timeout.TotalSeconds:0}s"
        );
    }

    private async Task TryDeleteVmAsync(string vmName)
    {
        try
        {
            await _backend.DeleteVmAsync(vmName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Delete of VM {VmName} failed (may not exist)", vmName);
        }
    }

    private async Task TryCreateSnapshotAsync(string vmName, string name)
    {
        try
        {
            await _backend.CreateSnapshotAsync(vmName, name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Snapshot '{Name}' for {VmName} failed", name, vmName);
        }
    }

    public static string ErrorSummary(string? output)
    {
        string cleaned = ClixmlCleaner.Clean(output);
        int marker = cleaned.IndexOf("[stderr]", StringComparison.Ordinal);
        string source = marker >= 0 ? cleaned[(marker + "[stderr]".Length)..] : "";
        string? line = source
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(line))
            return "";
        return ": " + (line.Length > 300 ? line[..300] : line);
    }

    private static string WriteProvisionLog(AppSettings settings, string key, string content)
    {
        content = LogRedactor.Redact(ClixmlCleaner.Clean(content), settings.DefaultVmPassword);
        string dir = Path.Combine(settings.LocalVmPath, "environment-logs");
        if (!Directory.Exists(dir))
            DataDirectoryHardener.Harden(dir);
        string path = Path.Combine(dir, SanitizeVmName(key) + ".log");
        File.WriteAllText(path, content ?? "");
        return path;
    }

    private string? ResolveExtractedFolder(AppSettings settings, string image, string version)
    {
        string root = Path.Combine(settings.LocalVmPath, "extracted");
        if (!Directory.Exists(root))
            return null;

        bool matchAny = string.IsNullOrWhiteSpace(image);
        foreach (string dir in Directory.GetDirectories(root))
        {
            LocalImageMetadata? meta = _localImages.LoadMetadata(dir);
            bool imageMatch =
                matchAny
                || Matches(meta?.ParentImageId, image)
                || Matches(meta?.ParentImageName, image)
                || string.Equals(Path.GetFileName(dir), image, StringComparison.OrdinalIgnoreCase);
            bool versionMatch =
                string.IsNullOrWhiteSpace(version) || Matches(meta?.Version, version);
            if (imageMatch && versionMatch)
                return dir;
        }
        return null;
    }

    private static bool Matches(string? a, string b) =>
        a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private async Task<EnvironmentView> ToViewAsync(EnvironmentMetadata env, bool resolveIp)
    {
        AppSettings settings = _settings.Load();
        string? rdpTarget = null;
        if (!string.IsNullOrWhiteSpace(settings.RdpDomainSuffix))
            rdpTarget = $"{env.VmName}.{settings.RdpDomainSuffix.TrimStart('.')}";
        else if (resolveIp && env.Status == EnvironmentStatus.Ready)
            rdpTarget = await _ipResolver.ResolveIpAsync(env.VmName);

        string? taskId = _tasks
            .Tasks.FirstOrDefault(t =>
                t.Title == TaskTitle(env.Key) && !t.IsComplete && !t.IsFailed && !t.IsCancelled
            )
            ?.Id;

        return new EnvironmentView
        {
            Key = env.Key,
            VmName = env.VmName,
            Owner = env.Owner,
            Labels = env.Labels,
            Status = env.Status,
            CreatedAt = env.CreatedAt,
            ExpiresAt = env.ExpiresAt,
            LastError = env.LastError,
            AccessEmails = env.AccessEmails,
            RdpTarget = rdpTarget,
            TaskId = taskId,
            CreatedBy = env.CreatedBy,
            Template = env.Template,
            ShellProfiles = env.ShellProfiles,
            ReadyAt = env.ReadyAt,
        };
    }

    private async Task SendOwnerMailAsync(EnvironmentMetadata env, string subject, string body)
    {
        try
        {
            UserAccount? user = _users.GetByUsername(env.Owner);
            string? to =
                user == null ? null
                : user.IsAdmin ? user.Email
                : EmailValidator.IsValid(user.Username) ? user.Username
                : user.Email;
            if (string.IsNullOrWhiteSpace(to))
                return;
            await _email.SendAsync(to, subject, body);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send owner mail for {Key}", env.Key);
        }
    }

    private static string ReadyBody(EnvironmentMetadata env)
    {
        string labels = string.Join(
            "",
            env.Labels.Select(kv =>
                $"<li><b>{PublicUrl.Encode(kv.Key)}:</b> {System.Net.WebUtility.HtmlEncode(kv.Value)}</li>"
            )
        );
        return $@"<h2>Test environment ready</h2>
<p>Environment <b>{PublicUrl.Encode(env.Key)}</b> (VM <b>{PublicUrl.Encode(env.VmName)}</b>) is ready to use.</p>
<ul>{labels}</ul>
<p>Connect via the VmManager client; it expires at {env.ExpiresAt:u}.</p>";
    }

    public static string SanitizeVmName(string key)
    {
        char[] chars = key.Trim()
            .ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '-')
            .ToArray();
        string name = new string(chars).Trim('-');
        if (name.Length > 60)
            name = name[..60].Trim('-');
        return string.IsNullOrEmpty(name) ? "env" : name;
    }
}
