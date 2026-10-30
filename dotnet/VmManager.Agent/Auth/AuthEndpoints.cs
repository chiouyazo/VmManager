using Microsoft.AspNetCore.Authentication;
using VmManager.Agent.Services;

namespace VmManager.Agent.Auth;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/auth/login",
                async (HttpContext context, UserService users) =>
                {
                    IFormCollection form = await context.Request.ReadFormAsync();
                    string username = form["username"].ToString().Trim();
                    string password = form["password"].ToString();

                    if (!users.ValidateCredentials(username, password))
                        return Results.Redirect("/login?error=1");

                    UserAccount? account = users.GetByUsername(username);
                    if (account == null)
                        return Results.Redirect("/login?error=1");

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
