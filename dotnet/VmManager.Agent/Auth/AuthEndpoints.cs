using Microsoft.AspNetCore.Authentication;
using VmManager.Agent.Services;
using VmManager.Agent.Services.Monitoring;

namespace VmManager.Agent.Auth;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/auth/login",
                async (
                    HttpContext context,
                    UserService users,
                    LoginThrottle throttle,
                    LoginAttemptTracker attempts
                ) =>
                {
                    IFormCollection form = await context.Request.ReadFormAsync();
                    string username = form["username"].ToString().Trim();
                    string password = form["password"].ToString();
                    string? address = context.Connection.RemoteIpAddress?.ToString();

                    if (throttle.IsBlocked(username, address, out TimeSpan retryAfter))
                    {
                        context.Response.Headers.RetryAfter = (
                            (int)Math.Ceiling(retryAfter.TotalSeconds)
                        ).ToString();
                        return Results.Redirect("/login?error=locked");
                    }

                    if (!users.ValidateCredentials(username, password))
                    {
                        throttle.RecordFailure(username, address);
                        attempts.RecordFailedAttempt(username, address);
                        return Results.Redirect("/login?error=1");
                    }

                    UserAccount? account = users.GetByUsername(username);
                    if (account == null)
                        return Results.Redirect("/login?error=1");
                    throttle.RecordSuccess(username, address);

                    await context.SignInAsync(
                        AuthSchemes.Cookie,
                        UserPrincipalFactory.Create(account),
                        new AuthenticationProperties { IsPersistent = true }
                    );

                    return Results.Redirect(
                        account.MustChangePassword ? "/change-password" : "/vms"
                    );
                }
            )
            .AllowAnonymous()
            .DisableAntiforgery();

        app.MapGet(
                "/auth/logout",
                async (HttpContext context) =>
                {
                    await context.SignOutAsync(AuthSchemes.Cookie);
                    return Results.Redirect("/login");
                }
            )
            .AllowAnonymous();
    }
}
