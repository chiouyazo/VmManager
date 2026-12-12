namespace VmManager.Agent.Auth;

public sealed class VmHostPathGuardMiddleware
{
    private static readonly string[] AllowedPrefixes =
    [
        "/guac",
        "/api/guac/share",
        "/auth",
        "/login",
        "/change-password",
        "/_blazor",
        "/_framework",
        "/_content",
        "/health",
    ];

    private static readonly string[] AssetExtensions =
    [
        ".css",
        ".js",
        ".map",
        ".png",
        ".ico",
        ".svg",
        ".woff",
        ".woff2",
    ];

    private readonly RequestDelegate _next;

    public VmHostPathGuardMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    public static bool IsAllowed(PathString path)
    {
        foreach (string prefix in AllowedPrefixes)
        {
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            return false;

        string extension = Path.GetExtension(path.Value ?? "");
        return AssetExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (VmHostRequest.IsVmHost(context) && !IsAllowed(context.Request.Path))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
        return _next(context);
    }
}
