using System.Net;

namespace VmManager.Client;

public sealed class EnvironmentsApi
{
    private readonly ApiTransport _t;

    internal EnvironmentsApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<List<EnvironmentView>> ListAsync(CancellationToken cancellationToken = default) =>
        _t.GetAsync<List<EnvironmentView>>("api/environments", cancellationToken);

    public Task<EnvironmentView> GetAsync(
        string key,
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<EnvironmentView>(Path(key), cancellationToken);

    public Task<string> GetLogAsync(string key, CancellationToken cancellationToken = default) =>
        _t.GetStringAsync(Path(key) + "/log", cancellationToken);

    /// <summary>Starts provisioning. The response carries the task id; use <see cref="WaitAsync"/> to wait for the result.</summary>
    public Task<EnvironmentProvisionAccepted> ProvisionAsync(
        EnvironmentProvisionRequest request,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<EnvironmentProvisionAccepted>(
            HttpMethod.Post,
            "api/environments",
            request,
            cancellationToken
        );

    /// <summary>Provisions and waits until the environment is Ready. Throws when it ends up Failed.</summary>
    public async Task<EnvironmentView> ProvisionAndWaitAsync(
        EnvironmentProvisionRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        await ProvisionAsync(request, cancellationToken);
        return await WaitAsync(request.Key, timeout, cancellationToken);
    }

    /// <summary>
    /// Long-polls until the environment is Ready or Expiring. Throws <see cref="VmManagerApiException"/>
    /// when it is Failed and <see cref="TimeoutException"/> when the timeout elapses.
    /// </summary>
    public async Task<EnvironmentView> WaitAsync(
        string key,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(30));

        while (true)
        {
            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"Environment '{key}' was not ready in time.");

            int seconds = (int)Math.Clamp(remaining.TotalSeconds, 1, 60);
            (HttpStatusCode status, EnvironmentView? view) = await _t.TrySendAsync<EnvironmentView>(
                HttpMethod.Get,
                $"{Path(key)}/wait?timeoutSeconds={seconds}",
                null,
                cancellationToken
            );

            if (status == HttpStatusCode.NotFound || view == null)
                throw new VmManagerApiException(
                    HttpStatusCode.NotFound,
                    $"Environment '{key}' does not exist."
                );
            if (view.Status == EnvironmentStatus.Failed)
                throw new VmManagerApiException(
                    HttpStatusCode.Conflict,
                    $"Environment '{key}' failed: {view.LastError}"
                );
            if (view.Status is EnvironmentStatus.Ready or EnvironmentStatus.Expiring)
                return view;
        }
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        _t.SendAsync(HttpMethod.Delete, Path(key), null, cancellationToken);

    public Task<EnvironmentExtended> ExtendAsync(
        string key,
        int minutes,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<EnvironmentExtended>(
            HttpMethod.Post,
            Path(key) + "/extend",
            new { minutes },
            cancellationToken
        );

    /// <summary>Restores the "ready" snapshot. Wait for the result with <see cref="WaitAsync"/>.</summary>
    public Task<EnvironmentProvisionAccepted> ResetAsync(
        string key,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<EnvironmentProvisionAccepted>(
            HttpMethod.Post,
            Path(key) + "/reset",
            null,
            cancellationToken
        );

    public Task<EnvironmentProvisionAccepted> ResumeAsync(
        string key,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<EnvironmentProvisionAccepted>(
            HttpMethod.Post,
            Path(key) + "/resume",
            null,
            cancellationToken
        );

    private static string Path(string key) => $"api/environments/{ApiTransport.Escape(key)}";
}

public sealed class PoolsApi
{
    private readonly ApiTransport _t;

    internal PoolsApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<List<PoolDefinition>> ListAsync(CancellationToken cancellationToken = default) =>
        _t.GetAsync<List<PoolDefinition>>("api/pools", cancellationToken);

    public Task<PoolDefinition> GetAsync(
        string id,
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<PoolDefinition>(Path(id), cancellationToken);

    public Task<PoolDefinition> CreateAsync(
        PoolDefinition pool,
        CancellationToken cancellationToken = default
    ) => _t.SendAsync<PoolDefinition>(HttpMethod.Post, "api/pools", pool, cancellationToken);

    public Task<PoolDefinition> UpdateAsync(
        PoolDefinition pool,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(pool);
        return _t.SendAsync<PoolDefinition>(HttpMethod.Put, Path(pool.Id), pool, cancellationToken);
    }

    public Task DeleteAsync(
        string id,
        bool deleteVms = true,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync(
            HttpMethod.Delete,
            Path(id) + (deleteVms ? "" : "?deleteVms=false"),
            null,
            cancellationToken
        );

    /// <summary>Takes a ready VM from the pool. With <see cref="ClaimPoolRequest.WaitSeconds"/> it waits for stock.</summary>
    public Task<ClaimPoolResponse> ClaimAsync(
        string id,
        ClaimPoolRequest? request = null,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<ClaimPoolResponse>(
            HttpMethod.Post,
            Path(id) + "/claim",
            request ?? new ClaimPoolRequest(),
            cancellationToken
        );

    public Task<PoolMetrics> GetMetricsAsync(
        string id,
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<PoolMetrics>(Path(id) + "/metrics", cancellationToken);

    public Task<List<PoolMetrics>> ListMetricsAsync(
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<List<PoolMetrics>>("api/pools/metrics", cancellationToken);

    public Task<List<PoolVmInfo>> GetVmsAsync(
        string id,
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<List<PoolVmInfo>>(Path(id) + "/vms", cancellationToken);

    public Task ReplenishAsync(string id, CancellationToken cancellationToken = default) =>
        _t.SendAsync(HttpMethod.Post, Path(id) + "/replenish", null, cancellationToken);

    private static string Path(string id) => $"api/pools/{ApiTransport.Escape(id)}";
}
