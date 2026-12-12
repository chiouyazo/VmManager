using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using VmManager.Agent.Auth;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class MustChangePasswordMiddlewareTests
{
    private static async Task<(DefaultHttpContext Context, bool Reached)> RunAsync(
        string method,
        string path,
        string authType
    )
    {
        DefaultHttpContext context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        context.User = new ClaimsPrincipal(
            new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, "u@example.com"),
                    new Claim(AuthSchemes.MustChangePasswordClaim, "true"),
                ],
                authType
            )
        );
        bool reached = false;
        MustChangePasswordMiddleware middleware = new MustChangePasswordMiddleware(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);
        return (context, reached);
    }

    [Theory]
    [InlineData("GET", "/change-password")]
    [InlineData("GET", "/login")]
    [InlineData("POST", "/auth/change-password")]
    [InlineData("POST", "/auth/logout")]
    [InlineData("GET", "/_blazor")]
    [InlineData("POST", "/_blazor/negotiate")]
    [InlineData("GET", "/_framework/blazor.web.js")]
    [InlineData("GET", "/_content/MudBlazor/MudBlazor.min.css")]
    [InlineData("GET", "/app.css")]
    [InlineData("GET", "/health")]
    [InlineData("GET", "/api/auth/me")]
    public async Task Cookie_user_reaches_the_password_change_surface(string method, string path)
    {
        (DefaultHttpContext context, bool reached) = await RunAsync(
            method,
            path,
            AuthSchemes.Cookie
        );

        reached.Should().BeTrue();
        context.Response.StatusCode.Should().Be(200);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/vms")]
    [InlineData("/users")]
    [InlineData("/tokens")]
    public async Task Cookie_user_is_redirected_away_from_pages(string path)
    {
        (DefaultHttpContext context, bool reached) = await RunAsync(
            "GET",
            path,
            AuthSchemes.Cookie
        );

        reached.Should().BeFalse();
        context.Response.StatusCode.Should().Be(302);
        context.Response.Headers.Location.ToString().Should().Be("/change-password");
    }

    [Theory]
    [InlineData("POST", "/vms")]
    [InlineData("GET", "/api/vms")]
    [InlineData("POST", "/api/users")]
    [InlineData("POST", "/hubs/progress/negotiate")]
    public async Task Cookie_user_is_rejected_for_everything_else(string method, string path)
    {
        (DefaultHttpContext context, bool reached) = await RunAsync(
            method,
            path,
            AuthSchemes.Cookie
        );

        reached.Should().BeFalse();
        context.Response.StatusCode.Should().Be(403);
    }

    [Theory]
    [InlineData("/vms")]
    [InlineData("/change-password")]
    [InlineData("/api/vms")]
    public async Task Basic_user_is_limited_to_the_auth_api(string path)
    {
        (DefaultHttpContext context, bool reached) = await RunAsync("GET", path, AuthSchemes.Basic);

        reached.Should().BeFalse();
        context.Response.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task Users_without_the_flag_pass()
    {
        DefaultHttpContext context = new DefaultHttpContext();
        context.Request.Path = "/vms";
        context.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.Name, "u")], AuthSchemes.Cookie)
        );
        bool reached = false;
        MustChangePasswordMiddleware middleware = new MustChangePasswordMiddleware(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        reached.Should().BeTrue();
    }
}
