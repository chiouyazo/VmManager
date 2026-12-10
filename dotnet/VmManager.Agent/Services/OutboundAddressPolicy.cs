using System.Net;
using System.Net.Sockets;
using VmManager.Backends.Shared;

namespace VmManager.Agent.Services;

/// <summary>Blocks outbound connections to internal addresses, for user supplied targets such as webhooks.</summary>
public static class OutboundAddressPolicy
{
    private static readonly string[] PrivateRanges =
    [
        "10.0.0.0/8",
        "172.16.0.0/12",
        "192.168.0.0/16",
        "100.64.0.0/10",
        "fc00::/7",
    ];

    public static bool IsBlocked(IPAddress address, bool allowPrivate)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return !allowPrivate;

        if (
            address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast)
            || address.IsIPv6Multicast
            || address.IsIPv6LinkLocal
            || GuestNetworkPolicy.IsInRange(address, "224.0.0.0/4")
            || GuestNetworkPolicy.IsInRange(address, "169.254.0.0/16")
            || GuestNetworkPolicy.IsInRange(address, "0.0.0.0/8")
        )
            return true;

        return !allowPrivate && PrivateRanges.Any(r => GuestNetworkPolicy.IsInRange(address, r));
    }

    /// <summary>Returns null when the URL is acceptable, otherwise the reason. Hostnames that cannot be resolved yet pass.</summary>
    public static async Task<string?> ValidateUrlAsync(
        Uri uri,
        bool allowPrivate,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return "URLs with embedded credentials are not allowed.";

        IPAddress[] addresses;
        if (IPAddress.TryParse(uri.IdnHost, out IPAddress? literal))
            addresses = [literal];
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(uri.IdnHost, cancellationToken);
            }
            catch (SocketException)
            {
                return null;
            }
        }

        foreach (IPAddress address in addresses)
        {
            if (IsBlocked(address, allowPrivate))
                return $"The target resolves to {address}, which is an internal address.";
        }
        return null;
    }

    public static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        bool allowPrivate,
        CancellationToken cancellationToken
    )
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(
            context.DnsEndPoint.Host,
            cancellationToken
        );
        IPAddress? target = addresses.FirstOrDefault(a => !IsBlocked(a, allowPrivate));
        if (target == null || addresses.Any(a => IsBlocked(a, allowPrivate)))
            throw new HttpRequestException(
                $"Connection to {context.DnsEndPoint.Host} blocked: internal address."
            );

        Socket socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        try
        {
            await socket.ConnectAsync(
                new IPEndPoint(target, context.DnsEndPoint.Port),
                cancellationToken
            );
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
