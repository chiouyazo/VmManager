using System.Security.Claims;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Features.Network;

public sealed class VmMetadataException : Exception
{
    public VmMetadataException(string message)
        : base(message) { }
}

/// <summary>Validates and applies label, TTL and endpoint changes to VMs.</summary>
public sealed class VmMetadataService
{
    public const int MaxLabels = 50;
    public const int MaxLabelLength = 256;
    public const int MaxEndpoints = 50;

    private readonly VmMetadataStore _store;
    private readonly VmOwnershipService _ownership;
    private readonly VmEventPublisher _events;
    private readonly SettingsService _settings;
    private readonly TimeProvider _time;

    public VmMetadataService(
        VmMetadataStore store,
        VmOwnershipService ownership,
        VmEventPublisher events,
        SettingsService settings,
        TimeProvider time
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(ownership);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _ownership = ownership;
        _events = events;
        _settings = settings;
        _time = time;
    }

    public VmMetadata Get(string vmName) => _store.Get(vmName);

    public VmMetadata Update(string vmName, UpdateVmMetadataRequest request, ClaimsPrincipal caller)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);

        bool privileged =
            caller.IsInRole("Admin") || caller.HasClaim(AuthSchemes.CanSetOwnerClaim, "true");
        ValidateLabels(request.Labels, privileged);

        int? ttl = request.TtlMinutes;
        if (ttl is <= 0)
            throw new VmMetadataException("ttlMinutes must be positive.");
        int maxTtl = EffectiveMaxVmTtl(privileged);
        if (ttl > maxTtl)
            throw new VmMetadataException($"ttlMinutes may not exceed {maxTtl}.");

        VmMetadata updated = _store.Update(
            vmName,
            entry =>
            {
                if (request.Labels != null)
                {
                    Dictionary<string, string> merged = request.MergeLabels
                        ? new Dictionary<string, string>(
                            entry.Labels,
                            StringComparer.OrdinalIgnoreCase
                        )
                        : entry
                            .Labels.Where(kv => VmLabels.IsSystem(kv.Key))
                            .ToDictionary(
                                kv => kv.Key,
                                kv => kv.Value,
                                StringComparer.OrdinalIgnoreCase
                            );
                    foreach ((string key, string value) in request.Labels)
                        merged[key.Trim()] = value ?? "";
                    entry.Labels = merged;
                }

                foreach (
                    string key in request.RemoveLabels.Where(k =>
                        privileged || !VmLabels.IsSystem(k)
                    )
                )
                    entry.Labels.Remove(key);

                if (request.ClearTtl)
                    entry.ExpiresAt = null;
                else if (ttl is { } minutes)
                    entry.ExpiresAt = _time.GetUtcNow().UtcDateTime.AddMinutes(minutes);
            }
        );

        _events.VmLabelsChanged(vmName, _ownership.GetOwner(vmName), updated.Labels);
        return updated;
    }

    public VmMetadata SetEndpoints(string vmName, IReadOnlyList<VmEndpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (endpoints.Count > MaxEndpoints)
            throw new VmMetadataException($"At most {MaxEndpoints} endpoints are allowed.");

        HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<VmEndpoint> clean = [];
        foreach (VmEndpoint endpoint in endpoints)
        {
            string name = (endpoint.Name ?? "").Trim();
            if (name.Length is 0 or > 64)
                throw new VmMetadataException("Endpoint names must be 1 to 64 characters.");
            if (endpoint.Port is < 1 or > 65535)
                throw new VmMetadataException($"Endpoint '{name}' has an invalid port.");
            if (!names.Add(name))
                throw new VmMetadataException($"Duplicate endpoint name '{name}'.");

            string protocol = string.IsNullOrWhiteSpace(endpoint.Protocol)
                ? "tcp"
                : endpoint.Protocol.Trim().ToLowerInvariant();
            clean.Add(
                new VmEndpoint
                {
                    Name = name,
                    Port = endpoint.Port,
                    Protocol = protocol,
                    Description = endpoint.Description ?? "",
                }
            );
        }

        return _store.Update(vmName, entry => entry.Endpoints = clean);
    }

    public void ApplyInitial(
        string vmName,
        IReadOnlyDictionary<string, string>? labels,
        int? ttlMinutes,
        string createdBy
    )
    {
        _store.Update(
            vmName,
            entry =>
            {
                foreach ((string key, string value) in labels ?? new Dictionary<string, string>())
                    entry.Labels[key] = value;
                if (ttlMinutes is > 0)
                    entry.ExpiresAt = _time.GetUtcNow().UtcDateTime.AddMinutes(ttlMinutes.Value);
                if (!string.IsNullOrEmpty(createdBy))
                    entry.CreatedBy = createdBy;
            }
        );
    }

    public int EffectiveMaxVmTtl(bool privileged)
    {
        AppSettings settings = _settings.Load();
        int env = settings.MaxEnvTtlMinutes > 0 ? settings.MaxEnvTtlMinutes : 4320;
        return privileged ? Math.Max(env, 60 * 24 * 365) : env;
    }

    public static void ValidateLabels(Dictionary<string, string>? labels, bool privileged)
    {
        if (labels == null)
            return;
        if (labels.Count > MaxLabels)
            throw new VmMetadataException($"At most {MaxLabels} labels are allowed.");

        foreach ((string key, string value) in labels)
        {
            string trimmed = (key ?? "").Trim();
            if (
                trimmed.Length is 0 or > 64
                || trimmed.Contains('=', StringComparison.Ordinal)
                || trimmed.Contains(',', StringComparison.Ordinal)
            )
                throw new VmMetadataException($"Invalid label key '{key}'.");
            if ((value ?? "").Length > MaxLabelLength)
                throw new VmMetadataException($"Label '{key}' is too long.");
            if (VmLabels.IsSystem(trimmed) && !privileged)
                throw new VmMetadataException(
                    $"Label keys starting with '{VmLabels.SystemPrefix}' are reserved."
                );
        }
    }
}
