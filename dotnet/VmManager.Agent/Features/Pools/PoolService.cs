using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using VmManager.Agent.Services.ImageVms;
using VmManager.Backends.Shared;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Pools;

public sealed class PoolException : Exception
{
    public PoolException(string message, int statusCode)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

/// <summary>
/// Warm pools: keeps pre-created, ready VMs per pool definition and hands them out on claim.
/// Pool VMs are owned by <c>pool:{id}</c> until claimed.
/// </summary>
public sealed partial class PoolService
{
    public const string PoolOwnerPrefix = "pool:";
    public const int MaxTargetSize = 50;
    private static readonly TimeSpan WarmDrainTimeout = TimeSpan.FromMinutes(2);

    private static readonly SemaphoreSlim ImageImportGate = new SemaphoreSlim(1, 1);

    private readonly PoolStore _store;
    private readonly TemplateService _templates;
    private readonly EnvironmentProvisioner _provisioner;
    private readonly IVmBackend _backend;
    private readonly IVmIpResolver _ipResolver;
    private readonly SettingsService _settings;
    private readonly IVmTrackingService _tracking;
    private readonly VmOwnershipService _ownership;
    private readonly VmMetadataService _vmMetadata;
    private readonly VmMetadataStore _metadataStore;
    private readonly ILocalImageMetadataService _localImages;
    private readonly VmEventPublisher _events;
    private readonly VmDeletionService _deletion;
    private readonly QuotaService _quota;
    private readonly AuthorizationService _authorization;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _time;
    private readonly ImageVmFactory _imageVms;
    private readonly ILogger<PoolService> _logger;

    private readonly ConcurrentDictionary<string, PoolCounters> _counters =
        new ConcurrentDictionary<string, PoolCounters>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _activeWarm = new ConcurrentDictionary<
        string,
        Task
    >(StringComparer.OrdinalIgnoreCase);
    private readonly object _signalLock = new object();
    private TaskCompletionSource _readySignal = NewSignal();
    private TaskCompletionSource _workSignal = NewSignal();

    public PoolService(
        PoolStore store,
        TemplateService templates,
        EnvironmentProvisioner provisioner,
        IVmBackend backend,
        IVmIpResolver ipResolver,
        SettingsService settings,
        IVmTrackingService tracking,
        VmOwnershipService ownership,
        VmMetadataService vmMetadata,
        VmMetadataStore metadataStore,
        ILocalImageMetadataService localImages,
        VmEventPublisher events,
        VmDeletionService deletion,
        QuotaService quota,
        AuthorizationService authorization,
        IConfiguration configuration,
        TimeProvider time,
        ImageVmFactory imageVms,
        ILogger<PoolService> logger
    )
    {
        ArgumentNullException.ThrowIfNull(imageVms);
        _imageVms = imageVms;
        _store = store;
        _templates = templates;
        _provisioner = provisioner;
        _backend = backend;
        _ipResolver = ipResolver;
        _settings = settings;
        _tracking = tracking;
        _ownership = ownership;
        _vmMetadata = vmMetadata;
        _metadataStore = metadataStore;
        _localImages = localImages;
        _events = events;
        _deletion = deletion;
        _quota = quota;
        _authorization = authorization;
        _configuration = configuration;
        _time = time;
        _logger = logger;
    }

    private sealed class PoolCounters
    {
        public long TotalClaims;
        public long FromStock;
        public long TimedOut;
        public long WarmFailures;
        public long WaitMsTotal;
        public long WarmCount;
        public double WarmSecondsTotal;
        public int ConsecutiveFailures;
        public DateTime NextAttemptUtc = DateTime.MinValue;
        public string? LastError;
        public DateTime? LastReplenishAt;
        public DateTime LastDemandUtc = DateTime.UtcNow;
    }

    private int MaxParallelWarm =>
        Math.Max(1, _configuration.GetValue("VmManager:PoolMaxParallelWarm", 2));

    public List<PoolDefinition> List() =>
        _store.GetPools().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public PoolDefinition? Get(string id) => _store.GetPool(id);

    public List<PoolVmInfo> GetVms(string poolId) => _store.GetVms(poolId);

    internal void MarkDemandForTests(string poolId, DateTime utc) =>
        _counters.GetOrAdd(poolId, _ => new PoolCounters()).LastDemandUtc = utc;

    public PoolDefinition Save(PoolDefinition pool, bool create, bool privileged = false)
    {
        ArgumentNullException.ThrowIfNull(pool);

        pool.Name = (pool.Name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(pool.Id))
            pool.Id = Slugify(pool.Name);
        pool.Id = pool.Id.Trim().ToLowerInvariant();
        if (!IdPattern().IsMatch(pool.Id))
            throw new PoolException(
                "Pool id may only contain a-z, 0-9 and '-' (1 to 32 characters).",
                400
            );
        if (pool.Name.Length == 0)
            pool.Name = pool.Id;
        if (string.IsNullOrWhiteSpace(pool.Template) && string.IsNullOrWhiteSpace(pool.Image))
            throw new PoolException("A pool needs a template or an image.", 400);
        if (
            !string.IsNullOrWhiteSpace(pool.Template)
            && _templates.IsSupported
            && _templates.Find(pool.Template) == null
        )
            throw new PoolException($"Template '{pool.Template}' not found.", 400);
        if (pool.TargetSize is < 0 or > MaxTargetSize)
            throw new PoolException($"targetSize must be between 0 and {MaxTargetSize}.", 400);
        if (pool.MaxSize != 0 && pool.MaxSize < pool.TargetSize)
            throw new PoolException("maxSize must be 0 or at least targetSize.", 400);
        if (pool.MemoryMb <= 0 || pool.CpuCount <= 0)
            throw new PoolException("memoryMb and cpuCount must be positive.", 400);
        if (pool.ClaimTtlMinutes < 0)
            throw new PoolException("claimTtlMinutes may not be negative.", 400);
        if (pool.MaxAgeMinutes < 0 || pool.IdleTtlMinutes < 0)
            throw new PoolException("maxAgeMinutes and idleTtlMinutes may not be negative.", 400);

        AppSettings saveSettings = _settings.Load();
        string? networkError = NetworkSpecValidator.ValidatePolicy(
            pool.Networks,
            saveSettings.EffectiveSecurity,
            saveSettings.Proxmox?.DefaultBridge ?? "vmbr0",
            privileged
        );
        if (networkError != null)
            throw new PoolException(networkError, 400);

        bool exists = _store.GetPool(pool.Id) != null;
        if (create && exists)
            throw new PoolException($"Pool '{pool.Id}' already exists.", 409);

        pool.Labels = new Dictionary<string, string>(
            (pool.Labels ?? []).Where(kv => !VmLabels.IsSystem(kv.Key)),
            StringComparer.OrdinalIgnoreCase
        );
        _store.UpsertPool(pool);
        _counters.GetOrAdd(pool.Id, _ => new PoolCounters()).LastDemandUtc = _time
            .GetUtcNow()
            .UtcDateTime;
        RequestReplenish();
        return pool;
    }

    public async Task<bool> DeleteAsync(string id, bool deleteIdleVms)
    {
        PoolDefinition? pool = _store.GetPool(id);
        if (pool == null)
            return false;

        _store.RemovePool(id);
        if (deleteIdleVms)
        {
            string prefix = EnvironmentService.SanitizeVmName(id) + "-";
            foreach (
                Task warming in _activeWarm
                    .Where(w => w.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(w => w.Value)
                    .ToList()
            )
            {
                try
                {
                    await warming.WaitAsync(WarmDrainTimeout);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Warming of a VM of pool {PoolId} did not finish", id);
                }
            }

            foreach (PoolVmInfo vm in _store.GetVms(id).Where(v => v.State != PoolVmState.Claimed))
                await RemoveVmAsync(vm);
        }
        _store.MutateVms(all =>
            all.RemoveAll(v =>
                string.Equals(v.PoolId, id, StringComparison.OrdinalIgnoreCase)
                && v.State != PoolVmState.Claimed
            )
        );
        _counters.TryRemove(id, out _);
        return true;
    }

    public PoolMetrics GetMetrics(string poolId)
    {
        PoolDefinition? pool = _store.GetPool(poolId);
        List<PoolVmInfo> vms = _store.GetVms(poolId);
        PoolCounters c = _counters.GetOrAdd(poolId, _ => new PoolCounters());

        return new PoolMetrics
        {
            PoolId = poolId,
            Target = pool?.TargetSize ?? 0,
            Ready = vms.Count(v => v.State == PoolVmState.Ready),
            Warming = vms.Count(v => v.State == PoolVmState.Warming),
            Claimed = vms.Count(v => v.State == PoolVmState.Claimed),
            Failed = vms.Count(v => v.State == PoolVmState.Failed),
            TotalClaims = Interlocked.Read(ref c.TotalClaims),
            ClaimsFromStock = Interlocked.Read(ref c.FromStock),
            ClaimsTimedOut = Interlocked.Read(ref c.TimedOut),
            WarmFailures = Interlocked.Read(ref c.WarmFailures),
            AverageWaitMs =
                c.TotalClaims == 0
                    ? 0
                    : (double)Interlocked.Read(ref c.WaitMsTotal) / c.TotalClaims,
            AverageWarmSeconds = c.WarmCount == 0 ? 0 : c.WarmSecondsTotal / c.WarmCount,
            LastError = c.LastError,
            LastReplenishAt = c.LastReplenishAt,
        };
    }

    public async Task<ClaimPoolResponse> ClaimAsync(
        string poolId,
        ClaimPoolRequest request,
        ClaimsPrincipal caller,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);

        PoolDefinition pool =
            _store.GetPool(poolId) ?? throw new PoolException($"Pool '{poolId}' not found.", 404);
        if (!pool.Enabled)
            throw new PoolException($"Pool '{pool.Id}' is disabled.", 409);

        string owner = _templates.ResolveOwner(request.Owner, caller);
        bool privileged = caller.IsInRole("Admin") || _authorization.IsTrustedService(caller);
        if (!privileged && request.Labels.Keys.Any(VmLabels.IsSystem))
            throw new PoolException(
                $"Label keys starting with '{VmLabels.SystemPrefix}' are reserved.",
                400
            );

        try
        {
            VmMetadataService.ValidateLabels(request.Labels, privileged);
        }
        catch (VmMetadataException ex)
        {
            throw new PoolException(ex.Message, 400);
        }

        AppSettings claimSettings = _settings.Load();
        int ttl =
            request.TtlMinutes
            ?? (
                pool.ClaimTtlMinutes > 0 ? pool.ClaimTtlMinutes : EffectiveDefaultTtl(claimSettings)
            );
        if (ttl <= 0)
            throw new PoolException("ttlMinutes must be positive.", 400);
        if (!privileged)
            ttl = Math.Min(ttl, _vmMetadata.EffectiveMaxVmTtl(false));

        QuotaCheckResult quota = await _quota.CheckCanCreateVmAsync(owner);
        if (!quota.Allowed)
            throw new PoolException(quota.Reason ?? "Quota exceeded.", 403);

        DateTime started = _time.GetUtcNow().UtcDateTime;
        PoolCounters counters = _counters.GetOrAdd(pool.Id, _ => new PoolCounters());
        counters.LastDemandUtc = started;
        DateTime deadline = started.AddSeconds(Math.Clamp(request.WaitSeconds, 0, 900));
        bool fromStock = true;
        PoolVmInfo? claimed = null;

        while (true)
        {
            claimed = TryTakeReady(pool.Id, owner);
            if (claimed != null)
                break;

            fromStock = false;
            RequestReplenish();

            TimeSpan remaining = deadline - _time.GetUtcNow().UtcDateTime;
            if (remaining <= TimeSpan.Zero)
            {
                Interlocked.Increment(ref counters.TimedOut);
                throw new PoolException(
                    request.WaitSeconds > 0
                        ? $"No VM became ready in pool '{pool.Id}' within {request.WaitSeconds}s."
                        : $"Pool '{pool.Id}' has no ready VM.",
                    409
                );
            }

            Task signal;
            lock (_signalLock)
            {
                signal = _readySignal.Task;
            }
            await Task.WhenAny(
                signal,
                Task.Delay(
                    remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2),
                    cancellationToken
                )
            );
            cancellationToken.ThrowIfCancellationRequested();
        }

        string vmName = claimed.VmName;
        try
        {
            _ownership.SetOwner(vmName, owner);

            Dictionary<string, string> labels = new Dictionary<string, string>(
                pool.Labels,
                StringComparer.OrdinalIgnoreCase
            );
            foreach ((string key, string value) in request.Labels)
                labels[key] = value;
            labels[VmLabels.Pool] = pool.Id;
            if (pool.ShellProfiles.Count > 0)
                labels[VmLabels.Profiles] = string.Join(",", pool.ShellProfiles);

            _vmMetadata.ApplyInitial(vmName, labels, ttl, caller.Identity?.Name ?? "");
            _metadataStore.Update(vmName, m => m.Labels.Remove(VmLabels.PoolState));
        }
        catch
        {
            _ownership.SetOwner(vmName, PoolOwnerPrefix + pool.Id);
            _store.MutateVms(all =>
            {
                PoolVmInfo? entry = all.Find(v => v.VmName == vmName);
                if (entry != null)
                    entry.State = PoolVmState.Ready;
                return 0;
            });
            throw;
        }

        long waited = (long)(_time.GetUtcNow().UtcDateTime - started).TotalMilliseconds;
        Interlocked.Increment(ref counters.TotalClaims);
        Interlocked.Add(ref counters.WaitMsTotal, waited);
        if (fromStock)
            Interlocked.Increment(ref counters.FromStock);

        _events.Pool(VmEventTypes.PoolClaimed, pool.Id, vmName, owner);
        RequestReplenish();

        VmMetadata meta = _metadataStore.Get(vmName);
        string? ip = await _ipResolver.ResolveIpAsync(vmName, cancellationToken);
        AppSettings s = _settings.Load();
        return new ClaimPoolResponse
        {
            VmName = vmName,
            PoolId = pool.Id,
            Owner = owner,
            IpAddress = ip,
            RdpTarget = string.IsNullOrWhiteSpace(s.RdpDomainSuffix)
                ? ip
                : $"{vmName}.{s.RdpDomainSuffix.TrimStart('.')}",
            ExpiresAt = meta.ExpiresAt,
            Labels = meta.Labels,
            WaitedMs = waited,
            FromStock = fromStock,
        };
    }

    public void RequestReplenish()
    {
        lock (_signalLock)
        {
            _workSignal.TrySetResult();
        }
    }

    public async Task WaitForWorkAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        Task signal;
        lock (_signalLock)
        {
            if (_workSignal.Task.IsCompleted)
                _workSignal = NewSignal();
            signal = _workSignal.Task;
        }

        await Task.WhenAny(signal, Task.Delay(interval, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        lock (_signalLock)
        {
            if (_workSignal.Task.IsCompleted)
                _workSignal = NewSignal();
        }
    }

    /// <summary>Reconciles pool state with the backend and starts warming VMs where stock is missing.</summary>
    public async Task ReplenishAsync(CancellationToken cancellationToken)
    {
        HashSet<string>? live = await TryGetLiveVmNamesAsync();
        if (live != null)
            await ReconcileAsync(live);

        foreach (PoolDefinition pool in _store.GetPools())
        {
            PoolCounters counters = _counters.GetOrAdd(pool.Id, _ => new PoolCounters());
            counters.LastReplenishAt = _time.GetUtcNow().UtcDateTime;

            List<PoolVmInfo> entries = _store.GetVms(pool.Id);
            if (!pool.Enabled)
                continue;

            DateTime nowUtc = _time.GetUtcNow().UtcDateTime;
            if (pool.MaxAgeMinutes > 0)
            {
                TimeSpan maxAge = TimeSpan.FromMinutes(pool.MaxAgeMinutes);
                foreach (
                    PoolVmInfo aged in entries.Where(v =>
                        v.State == PoolVmState.Ready
                        && v.ReadyAt is { } readyAt
                        && nowUtc - readyAt > maxAge
                    )
                )
                    await RemoveVmAsync(aged);
                entries = _store.GetVms(pool.Id);
            }

            if (
                pool.IdleTtlMinutes > 0
                && nowUtc - counters.LastDemandUtc > TimeSpan.FromMinutes(pool.IdleTtlMinutes)
            )
            {
                foreach (PoolVmInfo idleVm in entries.Where(v => v.State == PoolVmState.Ready))
                    await RemoveVmAsync(idleVm);
                continue;
            }

            int idle = entries.Count(v => v.State is PoolVmState.Ready or PoolVmState.Warming);
            int limit = pool.MaxSize > 0 ? pool.MaxSize : pool.TargetSize;

            if (idle > limit)
            {
                foreach (
                    PoolVmInfo surplus in entries
                        .Where(v => v.State == PoolVmState.Ready)
                        .OrderBy(v => v.ReadyAt)
                        .Take(idle - limit)
                )
                    await RemoveVmAsync(surplus);
                continue;
            }

            int need = pool.TargetSize - idle;
            if (need <= 0 || _time.GetUtcNow().UtcDateTime < counters.NextAttemptUtc)
                continue;

            for (int i = 0; i < need && _activeWarm.Count < MaxParallelWarm; i++)
            {
                string vmName = NewVmName(pool);
                PoolDefinition snapshot = pool;
                Task task = Task.Run(
                    () => WarmOneAsync(snapshot, vmName, cancellationToken),
                    CancellationToken.None
                );
                _activeWarm[vmName] = task;
                _ = task.ContinueWith(
                    _ => _activeWarm.TryRemove(vmName, out Task? _),
                    TaskScheduler.Default
                );
            }
        }
    }

    public async Task WaitForIdleAsync()
    {
        while (_activeWarm.Count > 0)
            await Task.WhenAll(_activeWarm.Values);
    }

    internal async Task WarmOneAsync(
        PoolDefinition pool,
        string vmName,
        CancellationToken cancellationToken
    )
    {
        PoolCounters counters = _counters.GetOrAdd(pool.Id, _ => new PoolCounters());
        DateTime started = _time.GetUtcNow().UtcDateTime;
        string owner = PoolOwnerPrefix + pool.Id;
        if (_store.GetPool(pool.Id) == null)
            return;

        _store.MutateVms(all =>
        {
            all.Add(
                new PoolVmInfo
                {
                    PoolId = pool.Id,
                    VmName = vmName,
                    State = PoolVmState.Warming,
                    CreatedAt = started,
                }
            );
            return 0;
        });

        try
        {
            Dictionary<string, string> labels = new Dictionary<string, string>(
                pool.Labels,
                StringComparer.OrdinalIgnoreCase
            )
            {
                [VmLabels.Pool] = pool.Id,
                [VmLabels.PoolState] = "warming",
            };

            if (!string.IsNullOrWhiteSpace(pool.Template))
            {
                VmTemplate template =
                    _templates.Find(pool.Template)
                    ?? throw new InvalidOperationException(
                        $"Template '{pool.Template}' not found."
                    );
                await _templates.CreateVmCoreAsync(
                    new TemplateVmSpec
                    {
                        Template = template,
                        VmName = vmName,
                        Owner = owner,
                        CreatedBy = owner,
                        MemoryMb = pool.MemoryMb,
                        CpuCount = pool.CpuCount,
                        Options = new VmCloneOptions
                        {
                            FullClone = pool.FullClone,
                            Networks = pool.Networks,
                        },
                        Labels = labels,
                    },
                    null,
                    cancellationToken
                );
            }
            else
            {
                await CreateFromImageAsync(pool, vmName, owner, labels, cancellationToken);
            }

            await _backend.StartVmAsync(vmName);
            _events.VmState(vmName, "Running");

            string ip = await WaitForIpAsync(vmName, TimeSpan.FromMinutes(5), cancellationToken);
            AppSettings settings = _settings.Load();
            await _provisioner.WaitForGuestAsync(
                vmName,
                ip,
                settings,
                TimeSpan.FromMinutes(5),
                cancellationToken
            );
            if (!string.IsNullOrWhiteSpace(pool.Template))
                await _provisioner.EnsureComputerNameAsync(vmName, ip, settings, cancellationToken);

            if (!string.IsNullOrWhiteSpace(pool.WarmupScript))
            {
                ProvisionResult result = await _provisioner.RunAsync(
                    ip,
                    settings.DefaultVmUsername,
                    settings.DefaultVmPassword,
                    new EnvironmentProvisionSpec
                    {
                        ScriptBase64 = Convert.ToBase64String(
                            Encoding.UTF8.GetBytes(pool.WarmupScript)
                        ),
                        TimeoutSeconds = pool.WarmupTimeoutSeconds,
                    },
                    null,
                    cancellationToken
                );
                if (!result.Success)
                    throw new InvalidOperationException(
                        $"Warm-up script failed (exit {result.ExitCode})."
                    );
            }

            if (_store.GetPool(pool.Id) == null)
            {
                _logger.LogInformation(
                    "Pool {PoolId} was deleted while {VmName} warmed up; removing the VM",
                    pool.Id,
                    vmName
                );
                await RemoveVmAsync(
                    new PoolVmInfo
                    {
                        PoolId = pool.Id,
                        VmName = vmName,
                        State = PoolVmState.Warming,
                    }
                );
                return;
            }

            _metadataStore.Update(vmName, m => m.Labels[VmLabels.PoolState] = "ready");
            DateTime readyAt = _time.GetUtcNow().UtcDateTime;
            _store.MutateVms(all =>
            {
                PoolVmInfo? entry = all.Find(v => v.VmName == vmName);
                if (entry != null)
                {
                    entry.State = PoolVmState.Ready;
                    entry.ReadyAt = readyAt;
                }
                return 0;
            });

            counters.ConsecutiveFailures = 0;
            counters.NextAttemptUtc = DateTime.MinValue;
            Interlocked.Increment(ref counters.WarmCount);
            lock (counters)
            {
                counters.WarmSecondsTotal += (readyAt - started).TotalSeconds;
            }

            _events.Pool(VmEventTypes.PoolReady, pool.Id, vmName, owner);
            SignalReady();
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested
            )
        {
            _logger.LogWarning(ex, "Warming VM {VmName} for pool {PoolId} failed", vmName, pool.Id);
            Interlocked.Increment(ref counters.WarmFailures);
            counters.LastError = ex.Message;
            counters.ConsecutiveFailures++;
            counters.NextAttemptUtc = _time
                .GetUtcNow()
                .UtcDateTime.AddSeconds(
                    Math.Min(300, 5 * Math.Pow(2, Math.Min(counters.ConsecutiveFailures, 6)))
                );

            await RemoveVmAsync(new PoolVmInfo { PoolId = pool.Id, VmName = vmName });
            _events.Pool(VmEventTypes.PoolFailed, pool.Id, vmName, owner, ex.Message);
        }
        catch (OperationCanceledException)
        {
            await RemoveVmAsync(new PoolVmInfo { PoolId = pool.Id, VmName = vmName });
        }
    }

    private async Task CreateFromImageAsync(
        PoolDefinition pool,
        string vmName,
        string owner,
        Dictionary<string, string> labels,
        CancellationToken cancellationToken
    )
    {
        AppSettings settings = _settings.Load();
        string root = Path.Combine(settings.LocalVmPath, "extracted");
        string? folder = Directory.Exists(root)
            ? Directory
                .GetDirectories(root)
                .FirstOrDefault(dir =>
                {
                    LocalImageMetadata? meta = _localImages.LoadMetadata(dir);
                    bool imageMatch =
                        string.Equals(
                            meta?.ParentImageId,
                            pool.Image,
                            StringComparison.OrdinalIgnoreCase
                        )
                        || string.Equals(
                            meta?.ParentImageName,
                            pool.Image,
                            StringComparison.OrdinalIgnoreCase
                        )
                        || string.Equals(
                            Path.GetFileName(dir),
                            pool.Image,
                            StringComparison.OrdinalIgnoreCase
                        );
                    bool versionMatch =
                        string.IsNullOrWhiteSpace(pool.Version)
                        || string.Equals(
                            meta?.Version,
                            pool.Version,
                            StringComparison.OrdinalIgnoreCase
                        );
                    return imageMatch && versionMatch;
                })
            : null;
        if (folder == null)
            throw new InvalidOperationException(
                $"No locally extracted image matches '{pool.Image}'."
            );

        await ImageImportGate.WaitAsync(cancellationToken);
        try
        {
            await _imageVms.CreateVmAsync(
                new ImageVmRequest(folder, vmName, pool.MemoryMb, pool.CpuCount),
                onStatus: null,
                cancellationToken
            );
        }
        finally
        {
            ImageImportGate.Release();
        }

        _tracking.TrackVm(vmName, null);
        _ownership.SetOwner(vmName, owner);
        _vmMetadata.ApplyInitial(vmName, labels, null, owner);
        _events.VmCreated(vmName, owner);
    }

    private PoolVmInfo? TryTakeReady(string poolId, string owner)
    {
        DateTime now = _time.GetUtcNow().UtcDateTime;
        return _store.MutateVms(all =>
        {
            PoolVmInfo? next = all.Where(v =>
                    string.Equals(v.PoolId, poolId, StringComparison.OrdinalIgnoreCase)
                    && v.State == PoolVmState.Ready
                )
                .OrderBy(v => v.ReadyAt)
                .FirstOrDefault();
            if (next == null)
                return null;

            next.State = PoolVmState.Claimed;
            next.ClaimedAt = now;
            next.ClaimedBy = owner;
            return new PoolVmInfo
            {
                PoolId = next.PoolId,
                VmName = next.VmName,
                State = next.State,
                ClaimedAt = next.ClaimedAt,
                ClaimedBy = next.ClaimedBy,
            };
        });
    }

    private async Task ReconcileAsync(HashSet<string> live)
    {
        foreach (PoolVmInfo entry in _store.GetVms())
        {
            bool exists = live.Contains(entry.VmName);
            bool warmingNow = _activeWarm.ContainsKey(entry.VmName);

            bool poolExists = _store.GetPool(entry.PoolId) != null;
            if (!poolExists && entry.State != PoolVmState.Claimed && !warmingNow)
            {
                if (exists)
                    await RemoveVmAsync(entry);
                else
                    _store.MutateVms(all => all.RemoveAll(v => v.VmName == entry.VmName));
            }
            else if (entry.State == PoolVmState.Warming && !warmingNow)
                await RemoveVmAsync(entry);
            else if (!exists && entry.State != PoolVmState.Warming)
                _store.MutateVms(all => all.RemoveAll(v => v.VmName == entry.VmName));
        }
    }

    private async Task RemoveVmAsync(PoolVmInfo entry)
    {
        try
        {
            await _deletion.DeleteAsync(entry.VmName);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Delete of pool VM {VmName} failed (may not exist)", entry.VmName);
            try
            {
                await _backend.DeleteVmAsync(entry.VmName);
            }
            catch (Exception retryEx)
            {
                _logger.LogDebug(retryEx, "Second delete of {VmName} failed", entry.VmName);
            }
            await _deletion.CleanupRecordsAsync(entry.VmName, PoolOwnerPrefix + entry.PoolId);
        }

        HashSet<string>? live = await TryGetLiveVmNamesAsync();
        if (live != null && live.Contains(entry.VmName))
        {
            _logger.LogWarning(
                "Pool VM {VmName} still exists after delete; will retry on the next pass",
                entry.VmName
            );
            _store.MutateVms(all =>
            {
                PoolVmInfo? stuck = all.Find(v => v.VmName == entry.VmName);
                if (stuck != null)
                {
                    stuck.State = PoolVmState.Failed;
                    stuck.Error = "Delete failed, retrying.";
                }
                return 0;
            });
            return;
        }

        _store.MutateVms(all =>
            all.RemoveAll(v =>
                string.Equals(v.VmName, entry.VmName, StringComparison.OrdinalIgnoreCase)
            )
        );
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
            _logger.LogWarning(ex, "Could not list VMs for pool reconcile");
            return null;
        }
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
            await Task.Delay(2000, ct);
        }
        throw new TimeoutException(
            $"VM {vmName} did not report an IP within {timeout.TotalSeconds:0}s"
        );
    }

    private void SignalReady()
    {
        lock (_signalLock)
        {
            _readySignal.TrySetResult();
            _readySignal = NewSignal();
        }
    }

    private static TaskCompletionSource NewSignal() =>
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    private static string NewVmName(PoolDefinition pool)
    {
        string suffix = Guid.NewGuid().ToString("N")[..6];
        string baseName = EnvironmentService.SanitizeVmName(pool.Id);
        if (baseName.Length > 50)
            baseName = baseName[..50].Trim('-');
        return $"{baseName}-{suffix}";
    }

    private static int EffectiveDefaultTtl(AppSettings s) =>
        s.DefaultEnvTtlMinutes > 0 ? s.DefaultEnvTtlMinutes : EnvironmentService.DefaultTtlMinutes;

    private static string Slugify(string name)
    {
        string slug = SlugPattern().Replace(name.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length == 0)
            return "pool";
        return slug.Length > 32 ? slug[..32].Trim('-') : slug;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugPattern();
}
