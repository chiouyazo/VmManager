namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Routing;

public static class OriginCheck
{
    public static bool IsSameOrigin(HttpRequest request)
    {
        string? origin = request.Headers.Origin.FirstOrDefault();
        if (string.IsNullOrEmpty(origin))
            return true;

        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri))
            return false;

        return string.Equals(
            uri.Authority,
            request.Host.ToString(),
            StringComparison.OrdinalIgnoreCase
        );
    }
}
