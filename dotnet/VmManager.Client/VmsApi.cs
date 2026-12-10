using System.Net;

namespace VmManager.Client;

/// <summary>Filter for <see cref="VmsApi.ListAsync"/>.</summary>
public sealed class VmListFilter
{
    /// <summary>Label expressions, <c>key=value</c> or <c>key</c>. All must match.</summary>
    public List<string> Labels { get; } = [];

    public string? Owner { get; set; }
    public string? State { get; set; }
    public string? Name { get; set; }
}

public sealed class VmsApi
{
    private readonly ApiTransport _t;

    internal VmsApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<List<VmInstance>> ListAsync(
        VmListFilter? filter = null,
        CancellationToken cancellationToken = default
    )
    {
        List<string> query = [];
        if (filter != null)
        {
            query.AddRange(filter.Labels.Select(l => "label=" + ApiTransport.Escape(l)));
            if (!string.IsNullOrEmpty(filter.Owner))
                query.Add("owner=" + ApiTransport.Escape(filter.Owner));
            if (!string.IsNullOrEmpty(filter.State))
                query.Add("state=" + ApiTransport.Escape(filter.State));
            if (!string.IsNullOrEmpty(filter.Name))
                query.Add("name=" + ApiTransport.Escape(filter.Name));
        }

        string suffix = query.Count == 0 ? "" : "?" + string.Join("&", query);
        return _t.GetAsync<List<VmInstance>>("api/vms" + suffix, cancellationToken);
    }

    public Task<VmInstance> GetAsync(string name, CancellationToken cancellationToken = default) =>
        _t.GetAsync<VmInstance>(Path(name), cancellationToken);

    public Task StartAsync(string name, CancellationToken cancellationToken = default) =>
        _t.SendAsync(HttpMethod.Post, Path(name) + "/start", null, cancellationToken);

    public Task StopAsync(string name, CancellationToken cancellationToken = default) =>
        _t.SendAsync(HttpMethod.Post, Path(name) + "/stop", null, cancellationToken);

    public Task ResetAsync(string name, CancellationToken cancellationToken = default) =>
        _t.SendAsync(HttpMethod.Post, Path(name) + "/reset", null, cancellationToken);

    public Task DeleteAsync(string name, CancellationToken cancellationToken = default) =>
        _t.SendAsync(HttpMethod.Delete, Path(name), null, cancellationToken);

    public Task RenameAsync(
        string name,
        string newName,
        CancellationToken cancellationToken = default
    ) => _t.SendAsync(HttpMethod.Put, Path(name) + "/rename", new { newName }, cancellationToken);

    public Task SetNotesAsync(
        string name,
        string notes,
        CancellationToken cancellationToken = default
    ) => _t.SendAsync(HttpMethod.Put, Path(name) + "/notes", new { notes }, cancellationToken);

    public Task<VmMetadata> GetMetadataAsync(
        string name,
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<VmMetadata>(Path(name) + "/metadata", cancellationToken);

    /// <summary>Sets labels and/or a TTL. A VM with a TTL is deleted when it expires.</summary>
    public Task<VmMetadata> UpdateMetadataAsync(
        string name,
        UpdateVmMetadataRequest request,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<VmMetadata>(
            HttpMethod.Put,
            Path(name) + "/metadata",
            request,
            cancellationToken
        );

    public Task<List<VmEndpoint>> SetEndpointsAsync(
        string name,
        IEnumerable<VmEndpoint> endpoints,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<List<VmEndpoint>>(
            HttpMethod.Put,
            Path(name) + "/endpoints",
            new SetVmEndpointsRequest { Endpoints = [.. endpoints] },
            cancellationToken
        );

    public Task<List<VmEndpoint>> GetEndpointsAsync(
        string name,
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<List<VmEndpoint>>(Path(name) + "/endpoints", cancellationToken);

    /// <summary>IP, DNS name and RDP login. With <paramref name="probe"/> the endpoints and ports are checked for reachability.</summary>
    public Task<VmNetworkInfo> GetNetworkAsync(
        string name,
        bool probe = false,
        IEnumerable<int>? ports = null,
        CancellationToken cancellationToken = default
    )
    {
        string query = $"?probe={(probe ? "true" : "false")}";
        if (ports != null)
            query += "&ports=" + string.Join(",", ports);
        return _t.GetAsync<VmNetworkInfo>(Path(name) + "/network" + query, cancellationToken);
    }

    /// <summary>Polls until the VM reports a reachable guest control channel (see <see cref="GuestApi.GetReadyAsync"/>).</summary>
    public async Task<VmReadyInfo> WaitUntilReadyAsync(
        string name,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default
    )
    {
        TimeSpan interval = pollInterval ?? TimeSpan.FromSeconds(3);
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(10));
        VmReadyInfo? last = null;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                last = await _t.GetAsync<VmReadyInfo>(Path(name) + "/ready", cancellationToken);
                if (last.Ready)
                    return last;
            }
            catch (VmManagerApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                // The guest is still coming up.
            }
            await Task.Delay(interval, cancellationToken);
        }

        throw new TimeoutException(
            $"VM '{name}' was not ready in time. Last state: {last?.Message ?? last?.State ?? "unknown"}."
        );
    }

    private static string Path(string name) => $"api/vms/{ApiTransport.Escape(name)}";
}
