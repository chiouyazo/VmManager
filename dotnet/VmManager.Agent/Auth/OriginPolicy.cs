namespace VmManager.Agent.Auth;

public static class OriginPolicy
{
    public static bool IsConfiguredOrigin(string? origin, SecuritySettings security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (string.IsNullOrWhiteSpace(origin))
            return false;

        string normalized = Normalize(origin);
        if (security.AllowedOrigins.Any(o => Normalize(o) == normalized))
            return true;

        return Uri.TryCreate(security.PublicBaseUrl, UriKind.Absolute, out Uri? publicUri)
            && Normalize(publicUri.GetLeftPart(UriPartial.Authority)) == normalized;
    }

    public static bool IsSameOrigin(HttpRequest request, string? origin)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri))
            return false;
        return string.Equals(uri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string origin) => origin.Trim().TrimEnd('/').ToLowerInvariant();
}

/// <summary>Rejects browser-initiated cross-origin WebSocket upgrades to the tunnel endpoint.</summary>
public sealed class WebSocketOriginMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SettingsService _settings;

    public WebSocketOriginMiddleware(RequestDelegate next, SettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(settings);
        _next = next;
        _settings = settings;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (
            context.WebSockets.IsWebSocketRequest
            && context.Request.Path.StartsWithSegments("/api/vms")
            && context.Request.Path.Value!.EndsWith("/tunnel", StringComparison.OrdinalIgnoreCase)
        )
        {
            string origin = context.Request.Headers.Origin.ToString();
            if (
                origin.Length > 0
                && !OriginPolicy.IsSameOrigin(context.Request, origin)
                && !OriginPolicy.IsConfiguredOrigin(origin, _settings.Load().EffectiveSecurity)
            )
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }
        await _next(context);
    }
}

/// <summary>Redirects or rejects plain HTTP requests when HTTPS is required.</summary>
public sealed class HttpsEnforcementMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SettingsService _settings;

    public HttpsEnforcementMiddleware(RequestDelegate next, SettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(settings);
        _next = next;
        _settings = settings;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        SecuritySettings security = _settings.Load().EffectiveSecurity;
        if (!security.RequireHttps)
        {
            await _next(context);
            return;
        }

        if (context.Request.IsHttps)
        {
            context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
            await _next(context);
            return;
        }

        if (context.Request.Path.StartsWithSegments("/health"))
        {
            await _next(context);
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            string target =
                "https://"
                + context.Request.Host
                + context.Request.PathBase
                + context.Request.Path
                + context.Request.QueryString;
            context.Response.Redirect(target, permanent: false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("{\"error\":\"HTTPS is required.\"}");
    }
}
