using FluentAssertions;
using Microsoft.AspNetCore.Http;
using VmManager.Agent.Auth;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class RequestOriginGuardTests
{
    private static HttpRequest Request(string? origin, string? fetchSite)
    {
        DefaultHttpContext context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("agent.local:18275");
        if (origin != null)
            context.Request.Headers.Origin = origin;
        if (fetchSite != null)
            context.Request.Headers["Sec-Fetch-Site"] = fetchSite;
        return context.Request;
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, "same-origin", true)]
    [InlineData(null, "cross-site", false)]
    [InlineData(null, "same-site", false)]
    [InlineData("http://agent.local:18275", null, true)]
    [InlineData("https://evil.example", null, false)]
    [InlineData("null", null, false)]
    [InlineData("https://evil.example", "same-origin", true)]
    public void Cross_site_form_posts_are_rejected(string? origin, string? fetchSite, bool allowed)
    {
        RequestOriginGuard
            .IsAllowed(Request(origin, fetchSite), new SecuritySettings())
            .Should()
            .Be(allowed);
    }

    [Fact]
    public void Configured_origins_are_accepted_without_fetch_metadata()
    {
        SecuritySettings security = new SecuritySettings
        {
            AllowedOrigins = ["https://portal.example"],
        };

        RequestOriginGuard
            .IsAllowed(Request("https://portal.example", null), security)
            .Should()
            .BeTrue();
    }
}
