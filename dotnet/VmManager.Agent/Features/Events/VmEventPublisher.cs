using System.Collections.Concurrent;
using System.Security.Claims;

namespace VmManager.Agent.Features.Events;

/// <summary>Publishes domain events and de-duplicates VM state notifications from several sources.</summary>
public sealed class VmEventPublisher
{
    private readonly EventBus _bus;
    private readonly VmOwnershipService _ownership;
    private readonly ConcurrentDictionary<string, string> _lastStates = new ConcurrentDictionary<
        string,
        string
    >(StringComparer.OrdinalIgnoreCase);

    public VmEventPublisher(EventBus bus, VmOwnershipService ownership)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(ownership);
        _bus = bus;
        _ownership = ownership;
    }

    public EventBus Bus => _bus;

    public void SeedState(string vmName, string state) => _lastStates[vmName] = state;

    public List<string> GetKnownVms() => _lastStates.Keys.ToList();

    public void VmState(string vmName, string state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vmName);
        string previous = "";
        bool known = _lastStates.TryGetValue(vmName, out string? old);
        if (known)
            previous = old!;
        if (known && string.Equals(previous, state, StringComparison.OrdinalIgnoreCase))
            return;

        _lastStates[vmName] = state;
        _bus.Publish(
            new VmEvent
            {
                Type = known ? VmEventTypes.VmState : VmEventTypes.VmCreated,
                VmName = vmName,
                Owner = _ownership.GetOwner(vmName),
                State = state,
                PreviousState = known ? previous : null,
            }
        );
    }

    public void VmCreated(string vmName, string owner, string state = "Off")
    {
        _lastStates[vmName] = state;
        _bus.Publish(
            new VmEvent
            {
                Type = VmEventTypes.VmCreated,
                VmName = vmName,
                Owner = owner,
                State = state,
            }
        );
    }

    public void VmDeleted(string vmName, string owner)
    {
        _lastStates.TryRemove(vmName, out _);
        _bus.Publish(
            new VmEvent
            {
                Type = VmEventTypes.VmDeleted,
                VmName = vmName,
                Owner = owner,
            }
        );
    }

    public void VmLabelsChanged(string vmName, string owner, Dictionary<string, string> labels)
    {
        _bus.Publish(
            new VmEvent
            {
                Type = VmEventTypes.VmLabels,
                VmName = vmName,
                Owner = owner,
                Labels = new Dictionary<string, string>(labels),
            }
        );
    }

    public void EnvironmentStatus(EnvironmentMetadata env, string? message = null)
    {
        ArgumentNullException.ThrowIfNull(env);
        _bus.Publish(
            new VmEvent
            {
                Type = VmEventTypes.EnvironmentStatus,
                EnvironmentKey = env.Key,
                VmName = env.VmName,
                Owner = env.Owner,
                State = env.Status.ToString(),
                Message = message ?? env.LastError,
                Labels = new Dictionary<string, string>(env.Labels),
            }
        );
    }

    public void EnvironmentDeleted(EnvironmentMetadata env)
    {
        ArgumentNullException.ThrowIfNull(env);
        _bus.Publish(
            new VmEvent
            {
                Type = VmEventTypes.EnvironmentDeleted,
                EnvironmentKey = env.Key,
                VmName = env.VmName,
                Owner = env.Owner,
            }
        );
    }

    public void Pool(
        string type,
        string poolId,
        string vmName,
        string owner,
        string? message = null
    )
    {
        _bus.Publish(
            new VmEvent
            {
                Type = type,
                PoolId = poolId,
                VmName = vmName,
                Owner = owner,
                Message = message,
            }
        );
    }
}

/// <summary>Decides which events a caller may receive.</summary>
public sealed class EventVisibility
{
    private readonly AuthorizationService _authorization;
    private readonly VmSharingService _sharing;

    public EventVisibility(AuthorizationService authorization, VmSharingService sharing)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(sharing);
        _authorization = authorization;
        _sharing = sharing;
    }

    public bool CanSee(ClaimsPrincipal user, VmEvent evt)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(evt);

        if (
            user.IsInRole("Admin")
            || _authorization.IsTrustedService(user)
            || _authorization.HasPermission(user, Permission.VmViewAll)
        )
            return true;

        string name = user.Identity?.Name ?? "";
        if (
            !string.IsNullOrEmpty(evt.Owner)
            && string.Equals(evt.Owner, name, StringComparison.OrdinalIgnoreCase)
        )
            return true;

        if (
            !string.IsNullOrEmpty(evt.PoolId)
            && _authorization.HasPermission(user, Permission.PoolManage)
        )
            return true;

        if (string.IsNullOrEmpty(evt.VmName))
            return false;

        return _sharing
            .GetSharesForVm(evt.VmName)
            .Any(s =>
                string.Equals(s.SharedWithUsername, name, StringComparison.OrdinalIgnoreCase)
            );
    }
}
