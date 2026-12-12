using Microsoft.AspNetCore.Authentication;
using VmManager.Agent.Services;
using VmManager.Agent.Services.Monitoring;

namespace VmManager.Agent.Auth;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/auth/handoff",
                async (
                    HttpContext context,
                    HostHandoffStore handoffs,
                    UserService users,
                    string? token
                ) =>
                {
                    if (!handoffs.TryRedeem(token, context.Request.Host.Host, out string username))
                        return Results.Redirect("/login");

                    UserAccount? account = users.GetByUsername(username);
                    if (account == null || account.MustChangePassword)
                        return Results.Redirect("/login");

                    await context.SignInAsync(
                        AuthSchemes.Cookie,
                        UserPrincipalFactory.Create(account),
                        VmHostRequest.SessionProperties(context)
                    );
                    return Results.Redirect("/");
                }
            )
            .AllowAnonymous();

        app.MapPost(
                "/auth/login",
                async (
                    HttpContext context,
                    UserService users,
                    SettingsService settings,
                    LoginThrottle throttle,
                    LoginAttemptTracker attempts
                ) =>
                {
                    if (
                        !RequestOriginGuard.IsAllowed(
                            context.Request,
                            settings.Load().EffectiveSecurity
                        )
                    )
                        return Results.StatusCode(StatusCodes.Status403Forbidden);

                    IFormCollection form = await context.Request.ReadFormAsync();
                    string username = form["username"].ToString().Trim();
                    string password = form["password"].ToString();
                    string returnUrl = form["returnUrl"].ToString();
                    string returnQuery = ReturnUrl.IsLocal(returnUrl)
                        ? "&returnUrl=" + Uri.EscapeDataString(returnUrl)
                        : "";
                    string? address = context.Connection.RemoteIpAddress?.ToString();

                    if (throttle.IsBlocked(username, address, out TimeSpan retryAfter))
                    {
                        context.Response.Headers.RetryAfter = (
                            (int)Math.Ceiling(retryAfter.TotalSeconds)
                        ).ToString();
                        return Results.Redirect("/login?error=locked" + returnQuery);
                    }

                    if (!users.ValidateCredentials(username, password))
                    {
                        throttle.RecordFailure(username, address);
                        attempts.RecordFailedAttempt(username, address);
                        await Task.Delay(
                            throttle.GetFailureDelay(username),
                            context.RequestAborted
                        );
                        return Results.Redirect("/login?error=1" + returnQuery);
                    }

                    UserAccount? account = users.GetByUsername(username);
                    if (account == null)
                        return Results.Redirect("/login?error=1" + returnQuery);
                    throttle.RecordSuccess(username, address);

                    await context.SignInAsync(
                        AuthSchemes.Cookie,
                        UserPrincipalFactory.Create(account),
                        VmHostRequest.SessionProperties(context)
                    );

                    return Results.Redirect(
                        account.MustChangePassword
                            ? "/change-password"
                            : ReturnUrl.Resolve(returnUrl, "/vms")
                    );
                }
            )
            .AllowAnonymous()
            .DisableAntiforgery();

        app.MapPost(
                "/auth/change-password",
                async (
                    HttpContext context,
                    UserService users,
                    SettingsService settings,
                    LoginThrottle throttle
                ) =>
                {
                    SecuritySettings security = settings.Load().EffectiveSecurity;
                    if (!RequestOriginGuard.IsAllowed(context.Request, security))
                        return Results.StatusCode(StatusCodes.Status403Forbidden);

                    AuthenticateResult authentication = await context.AuthenticateAsync(
                        AuthSchemes.Cookie
                    );
                    string? username = authentication.Principal?.Identity?.Name;
                    if (!authentication.Succeeded || string.IsNullOrEmpty(username))
                        return Results.Redirect("/login");

                    IFormCollection form = await context.Request.ReadFormAsync();
                    string currentPassword = form["currentPassword"].ToString();
                    string newPassword = form["newPassword"].ToString();
                    string confirmPassword = form["confirmPassword"].ToString();

                    if (!string.Equals(newPassword, confirmPassword, StringComparison.Ordinal))
                        return Results.Redirect("/change-password?error=mismatch");
                    if (PasswordPolicy.Validate(newPassword, security) != null)
                        return Results.Redirect("/change-password?error=policy");

                    string? address = context.Connection.RemoteIpAddress?.ToString();
                    if (throttle.IsBlocked(username, address, out _))
                        return Results.Redirect("/change-password?error=locked");
                    if (!users.TryChangeOwnPassword(username, currentPassword, newPassword))
                    {
                        throttle.RecordFailure(username, address);
                        return Results.Redirect("/change-password?error=current");
                    }

                    UserAccount? account = users.GetByUsername(username);
                    if (account == null)
                        return Results.Redirect("/login");
                    await context.SignInAsync(
                        AuthSchemes.Cookie,
                        UserPrincipalFactory.Create(account),
                        VmHostRequest.SessionProperties(context)
                    );
                    return Results.Redirect("/vms");
                }
            )
            .AllowAnonymous()
            .DisableAntiforgery();

        app.MapPost(
                "/auth/logout",
                async (HttpContext context, SettingsService settings) =>
                {
                    if (
                        !RequestOriginGuard.IsAllowed(
                            context.Request,
                            settings.Load().EffectiveSecurity
                        )
                    )
                        return Results.StatusCode(StatusCodes.Status403Forbidden);

                    await context.SignOutAsync(AuthSchemes.Cookie);
                    return Results.Redirect("/login");
                }
            )
            .AllowAnonymous()
            .DisableAntiforgery();
    }
}
