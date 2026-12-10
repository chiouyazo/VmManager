using System.Net;
using System.Net.Sockets;
using VmManager.Contracts.Models;

namespace VmManager.Backends.Shared;

public sealed class GuestAddressRejectedException : InvalidOperationException
{
    public GuestAddressRejectedException(string message)
        : base(message) { }
}

/// <summary>
/// Decides which addresses the agent may talk to as a guest. Credentials and tunnel traffic
/// must never leave the guest networks, whatever a hypervisor reports as the guest address.
/// </summary>
public static class GuestNetworkPolicy
{
    private static readonly string[] DefaultSubnets =
    [
        "10.0.0.0/8",
        "172.16.0.0/12",
        "192.168.0.0/16",
        "fc00::/7",
    ];

    private static Func<SecuritySettings> _provider = () => new SecuritySettings();

    public static void Configure(Func<SecuritySettings> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
    }

    public static SecuritySettings Current => _provider();

    public static bool IsAllowed(string host, out string reason) =>
        IsAllowed(host, Current, out reason);

    public static bool IsAllowed(string? host, SecuritySettings settings, out string reason)
    {
        ArgumentNullException.ThrowIfNull(settings);
        reason = "";
        if (string.IsNullOrWhiteSpace(host) || !IPAddress.TryParse(host.Trim(), out IPAddress? ip))
        {
            reason = $"'{host}' is not an IP address";
            return false;
        }
        return IsAllowed(ip, settings, out reason);
    }

    public static bool IsAllowed(IPAddress ip, SecuritySettings settings, out string reason)
    {
        ArgumentNullException.ThrowIfNull(ip);
        ArgumentNullException.ThrowIfNull(settings);
        reason = "";

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
        {
            if (settings.AllowLoopbackGuests)
                return true;
            reason = $"{ip} is a loopback address";
            return false;
        }

        if (
            ip.Equals(IPAddress.Any)
            || ip.Equals(IPAddress.IPv6Any)
            || ip.Equals(IPAddress.Broadcast)
            || ip.IsIPv6Multicast
            || ip.IsIPv6LinkLocal
            || IsInRange(ip, "224.0.0.0/4")
            || IsInRange(ip, "169.254.0.0/16")
            || IsInRange(ip, "0.0.0.0/8")
        )
        {
            reason = $"{ip} is a link-local, multicast or unspecified address";
            return false;
        }

        IEnumerable<string> subnets = settings.AllowedGuestSubnets is { Count: > 0 }
            ? settings.AllowedGuestSubnets
            : DefaultSubnets;
        foreach (string subnet in subnets)
        {
            if (IsInRange(ip, subnet))
                return true;
        }

        reason = $"{ip} is outside the allowed guest subnets";
        return false;
    }

    public static void EnsureAllowed(string host)
    {
        if (!IsAllowed(host, out string reason))
            throw new GuestAddressRejectedException(
                $"Guest address rejected: {reason}. Adjust Security.AllowedGuestSubnets if this guest network is intended."
            );
    }

    public static bool IsInRange(IPAddress ip, string cidr)
    {
        if (!IPNetwork.TryParse(cidr.Trim(), out IPNetwork network))
            return false;
        if (ip.AddressFamily != network.BaseAddress.AddressFamily)
            return false;
        return network.Contains(ip);
    }

    public static bool IsValidCidr(string cidr) => IPNetwork.TryParse(cidr.Trim(), out _);
}
