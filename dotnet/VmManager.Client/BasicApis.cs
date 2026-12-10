namespace VmManager.Client;

/// <summary>Identity of the authenticated caller.</summary>
public sealed class AuthApi
{
    private readonly ApiTransport _t;

    internal AuthApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<AuthenticatedUser> GetCurrentUserAsync(
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<AuthenticatedUser>("api/auth/me", cancellationToken);
}

/// <summary>Personal and service API tokens.</summary>
public sealed class TokensApi
{
    private readonly ApiTransport _t;

    internal TokensApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<List<ApiTokenInfo>> ListAsync(
        bool all = false,
        CancellationToken cancellationToken = default
    ) =>
        _t.GetAsync<List<ApiTokenInfo>>(
            $"api/tokens?all={(all ? "true" : "false")}",
            cancellationToken
        );

    public Task<ApiTokenInfo> GetAsync(string id, CancellationToken cancellationToken = default) =>
        _t.GetAsync<ApiTokenInfo>($"api/tokens/{ApiTransport.Escape(id)}", cancellationToken);

    /// <summary>Creates a token. The secret in the response is shown only once. Needs an interactive (Basic) login.</summary>
    public Task<CreateApiTokenResponse> CreateAsync(
        CreateApiTokenRequest request,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<CreateApiTokenResponse>(
            HttpMethod.Post,
            "api/tokens",
            request,
            cancellationToken
        );

    public Task RevokeAsync(string id, CancellationToken cancellationToken = default) =>
        _t.SendAsync(
            HttpMethod.Delete,
            $"api/tokens/{ApiTransport.Escape(id)}",
            null,
            cancellationToken
        );
}

/// <summary>Background tasks started by the agent (VM creation, template creation and so on).</summary>
public sealed class TasksApi
{
    private readonly ApiTransport _t;

    internal TasksApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<BackgroundTaskInfo> GetAsync(
        string id,
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<BackgroundTaskInfo>($"api/tasks/{ApiTransport.Escape(id)}", cancellationToken);

    /// <summary>Polls until the task finished. Throws <see cref="VmManagerApiException"/> when it failed or was cancelled.</summary>
    public async Task<BackgroundTaskInfo> WaitAsync(
        string id,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default
    )
    {
        TimeSpan interval = pollInterval ?? TimeSpan.FromSeconds(1);
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(30));

        while (true)
        {
            BackgroundTaskInfo task = await GetAsync(id, cancellationToken);
            if (task.IsFailed)
                throw new VmManagerApiException(
                    System.Net.HttpStatusCode.InternalServerError,
                    $"Task '{task.Title}' failed: {task.ErrorMessage}"
                );
            if (task.IsCancelled)
                throw new VmManagerApiException(
                    System.Net.HttpStatusCode.Conflict,
                    $"Task '{task.Title}' was cancelled."
                );
            if (task.IsComplete)
                return task;

            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Task '{task.Title}' did not finish in time.");
            await Task.Delay(interval, cancellationToken);
        }
    }
}

/// <summary>Snapshots of a VM.</summary>
public sealed class SnapshotsApi
{
    private readonly ApiTransport _t;

    internal SnapshotsApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<List<VmSnapshot>> ListAsync(
        string vmName,
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<List<VmSnapshot>>(Path(vmName), cancellationToken);

    public Task CreateAsync(
        string vmName,
        string name,
        CancellationToken cancellationToken = default
    ) => _t.SendAsync(HttpMethod.Post, Path(vmName), new { name }, cancellationToken);

    public Task RestoreAsync(
        string vmName,
        string snapshotId,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync(
            HttpMethod.Post,
            $"{Path(vmName)}/{ApiTransport.Escape(snapshotId)}/restore",
            null,
            cancellationToken
        );

    public Task DeleteAsync(
        string vmName,
        string snapshotId,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync(
            HttpMethod.Delete,
            $"{Path(vmName)}/{ApiTransport.Escape(snapshotId)}",
            null,
            cancellationToken
        );

    public Task CloneAsync(
        string vmName,
        string snapshotId,
        string newName,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync(
            HttpMethod.Post,
            $"{Path(vmName)}/{ApiTransport.Escape(snapshotId)}/clone",
            new { newName },
            cancellationToken
        );

    private static string Path(string vmName) => $"api/vms/{ApiTransport.Escape(vmName)}/snapshots";
}

/// <summary>Reusable VM templates (Proxmox).</summary>
public sealed class TemplatesApi
{
    private readonly ApiTransport _t;

    internal TemplatesApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<List<VmTemplate>> ListAsync(CancellationToken cancellationToken = default) =>
        _t.GetAsync<List<VmTemplate>>("api/templates", cancellationToken);

    public Task<VmTemplate> GetAsync(
        string reference,
        CancellationToken cancellationToken = default
    ) =>
        _t.GetAsync<VmTemplate>(
            $"api/templates/{ApiTransport.Escape(reference)}",
            cancellationToken
        );

    /// <summary>Starts creating a template from a VM. Wait with <see cref="TasksApi.WaitAsync"/>.</summary>
    public Task<TaskAccepted> CreateAsync(
        CreateTemplateRequest request,
        CancellationToken cancellationToken = default
    ) => _t.SendAsync<TaskAccepted>(HttpMethod.Post, "api/templates", request, cancellationToken);

    /// <summary>Starts creating a VM from a template. Wait with <see cref="TasksApi.WaitAsync"/>.</summary>
    public Task<TaskAccepted> CreateVmAsync(
        string reference,
        CreateVmFromTemplateRequest request,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<TaskAccepted>(
            HttpMethod.Post,
            $"api/templates/{ApiTransport.Escape(reference)}/vms",
            request,
            cancellationToken
        );

    public Task DeleteAsync(string reference, CancellationToken cancellationToken = default) =>
        _t.SendAsync(
            HttpMethod.Delete,
            $"api/templates/{ApiTransport.Escape(reference)}",
            null,
            cancellationToken
        );
}

/// <summary>Shell profiles and RDP files.</summary>
public sealed class ProfilesApi
{
    private readonly ApiTransport _t;

    internal ProfilesApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<List<ShellProfile>> ListAsync(CancellationToken cancellationToken = default) =>
        _t.GetAsync<List<ShellProfile>>("api/profiles", cancellationToken);

    public Task<ShellProfile> GetAsync(string id, CancellationToken cancellationToken = default) =>
        _t.GetAsync<ShellProfile>($"api/profiles/{ApiTransport.Escape(id)}", cancellationToken);

    public Task<ShellProfile> CreateAsync(
        ShellProfile profile,
        CancellationToken cancellationToken = default
    ) => _t.SendAsync<ShellProfile>(HttpMethod.Post, "api/profiles", profile, cancellationToken);

    public Task<ShellProfile> UpdateAsync(
        ShellProfile profile,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(profile);
        return _t.SendAsync<ShellProfile>(
            HttpMethod.Put,
            $"api/profiles/{ApiTransport.Escape(profile.Id)}",
            profile,
            cancellationToken
        );
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        _t.SendAsync(
            HttpMethod.Delete,
            $"api/profiles/{ApiTransport.Escape(id)}",
            null,
            cancellationToken
        );

    /// <summary>Profiles the caller may use on a VM.</summary>
    public Task<List<ShellProfile>> ListForVmAsync(
        string vmName,
        CancellationToken cancellationToken = default
    ) =>
        _t.GetAsync<List<ShellProfile>>(
            $"api/vms/{ApiTransport.Escape(vmName)}/rdp-profiles",
            cancellationToken
        );

    /// <summary>Downloads the <c>.rdp</c> file for a VM. <paramref name="mode"/> is desktop, remoteapp or shell.</summary>
    public Task<string> GetRdpFileAsync(
        string vmName,
        string? mode = null,
        string? profileId = null,
        CancellationToken cancellationToken = default,
        string? user = null
    )
    {
        List<string> query = [];
        if (!string.IsNullOrEmpty(mode))
            query.Add("mode=" + ApiTransport.Escape(mode));
        if (!string.IsNullOrEmpty(profileId))
            query.Add("profile=" + ApiTransport.Escape(profileId));
        if (!string.IsNullOrEmpty(user))
            query.Add("user=" + ApiTransport.Escape(user));
        string suffix = query.Count == 0 ? "" : "?" + string.Join("&", query);
        return _t.GetStringAsync(
            $"api/vms/{ApiTransport.Escape(vmName)}/rdp-file{suffix}",
            cancellationToken
        );
    }

    /// <summary>
    /// Issues a one-time RDP proxy login. <paramref name="user"/> (service tokens with canSetOwner only)
    /// is the account the session runs as; <paramref name="ttl"/> defaults to 60 s and is capped at 300 s.
    /// </summary>
    public Task<RdpTicketResponse> CreateRdpTicketAsync(
        string vmName,
        string? user = null,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<RdpTicketResponse>(
            HttpMethod.Post,
            $"api/vms/{ApiTransport.Escape(vmName)}/rdp-ticket",
            new CreateRdpTicketRequest
            {
                User = user,
                TtlSeconds = ttl is null ? null : (int)Math.Ceiling(ttl.Value.TotalSeconds),
            },
            cancellationToken
        );
}

/// <summary>Event webhooks (admin).</summary>
public sealed class WebhooksApi
{
    private readonly ApiTransport _t;

    internal WebhooksApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<List<WebhookSubscription>> ListAsync(
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<List<WebhookSubscription>>("api/webhooks", cancellationToken);

    public Task<WebhookSubscription> CreateAsync(
        CreateWebhookRequest request,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync<WebhookSubscription>(
            HttpMethod.Post,
            "api/webhooks",
            request,
            cancellationToken
        );

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        _t.SendAsync(
            HttpMethod.Delete,
            $"api/webhooks/{ApiTransport.Escape(id)}",
            null,
            cancellationToken
        );
}
