namespace VmManager.Contracts.Models;

/// <summary>Well known values for <see cref="VmEvent.Type"/>.</summary>
public static class VmEventTypes
{
    public const string VmCreated = "vm.created";
    public const string VmDeleted = "vm.deleted";
    public const string VmState = "vm.state";
    public const string VmLabels = "vm.labels";
    public const string EnvironmentStatus = "env.status";
    public const string EnvironmentDeleted = "env.deleted";
    public const string PoolReady = "pool.vm-ready";
    public const string PoolClaimed = "pool.vm-claimed";
    public const string PoolFailed = "pool.vm-failed";
}

public sealed class VmEvent
{
    public long Id { get; set; }
    public DateTime Time { get; set; }
    public string Type { get; set; } = "";
    public string? VmName { get; set; }
    public string? EnvironmentKey { get; set; }
    public string? PoolId { get; set; }
    public string? Owner { get; set; }
    public string? State { get; set; }
    public string? PreviousState { get; set; }
    public string? Message { get; set; }
    public Dictionary<string, string> Labels { get; set; } = [];
}

public sealed class WebhookSubscription
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>Event type prefixes to deliver, e.g. <c>env.</c> or <c>vm.state</c>. Empty means all.</summary>
    public List<string> Types { get; set; } = [];

    public string Owner { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public bool Active { get; set; } = true;
    public DateTime? LastDeliveryAt { get; set; }
    public int? LastStatusCode { get; set; }
    public int ConsecutiveFailures { get; set; }
}

public sealed class CreateWebhookRequest
{
    public string Url { get; set; } = "";
    public string? Secret { get; set; }
    public List<string> Types { get; set; } = [];
}
