namespace VmManager.Agent.Auth;

public class MustChangePasswordMiddleware
{
    private const string ChangePasswordPath = "/change-password";

    private static readonly string[] UiPrefixes =
    [
        "/change-password",
        "/login",
        "/auth/",
        "/_blazor",
        "/_framework/",
        "/_content/",
    ];

    private static readonly HashSet<string> AssetExtensions = new HashSet<string>(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ".css",
        ".js",
        ".mjs",
        ".map",
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".svg",
        ".ico",
        ".woff",
        ".woff2",
        ".ttf",
    };

    private readonly RequestDelegate _next;

    public MustChangePasswordMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            bool mustChange = context.User.Claims.Any(c =>
                c.Type == AuthSchemes.MustChangePasswordClaim && c.Value == "true"
            );

            if (mustChange)
            {
                string path = context.Request.Path.Value ?? "";
                bool isApi = path.StartsWith("/api", StringComparison.OrdinalIgnoreCase);
                bool isCookieUser = context.User.Identity.AuthenticationType == AuthSchemes.Cookie;
                bool isAllowed =
                    path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/auth", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/health", StringComparison.OrdinalIgnoreCase)
                    || (isCookieUser && !isApi && IsUiPath(path));

                if (!isAllowed)
                {
                    if (
                        isCookieUser
                        && !isApi
                        && (
                            HttpMethods.IsGet(context.Request.Method)
                            || HttpMethods.IsHead(context.Request.Method)
                        )
                    )
                    {
                        context.Response.Redirect(ChangePasswordPath);
                        return;
                    }

                    context.Response.StatusCode = 403;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(
                        "{\"error\":\"Password change required. Please change your password before continuing.\"}"
                    );
                    return;
                }
            }
        }

        await _next(context);
    }

    private static bool IsUiPath(string path) =>
        UiPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        || AssetExtensions.Contains(Path.GetExtension(path));
}
