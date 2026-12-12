namespace VmManager.Agent.Auth;

public static class RequestOriginGuard
{
    public static bool IsAllowed(HttpRequest request, SecuritySettings security)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(security);

        string site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0)
            return string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase);

        string origin = request.Headers.Origin.ToString();
        if (origin.Length == 0)
            return true;
        return OriginPolicy.IsSameOrigin(request, origin)
            || OriginPolicy.IsConfiguredOrigin(origin, security);
    }
}
