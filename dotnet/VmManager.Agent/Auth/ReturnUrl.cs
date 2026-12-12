namespace VmManager.Agent.Auth;

public static class ReturnUrl
{
    public static bool IsLocal(string? url)
    {
        return url is { Length: > 0 }
            && url[0] == '/'
            && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'))
            && !url.Any(char.IsControl);
    }

    public static string Resolve(string? url, string fallback)
    {
        return url is not null && IsLocal(url) ? url : fallback;
    }

    public static string LoginUrl(string returnUrl)
    {
        return "/login?returnUrl=" + Uri.EscapeDataString(returnUrl);
    }
}
