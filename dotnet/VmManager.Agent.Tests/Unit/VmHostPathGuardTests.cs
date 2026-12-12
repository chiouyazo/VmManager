using FluentAssertions;
using Microsoft.AspNetCore.Http;
using VmManager.Agent.Auth;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class VmHostPathGuardTests
{
    [Theory]
    [InlineData("/guac")]
    [InlineData("/guac/tunnel")]
    [InlineData("/guac/lib/guacamole-common.esm.min.js")]
    [InlineData("/api/guac/share")]
    [InlineData("/auth/handoff")]
    [InlineData("/login")]
    [InlineData("/_blazor/negotiate")]
    [InlineData("/_framework/blazor.web.js")]
    [InlineData("/_content/MudBlazor/MudBlazor.min.css")]
    [InlineData("/app.css")]
    public void IsAllowed_PermitsTheViewerLoginAndAssets(string path)
    {
        VmHostPathGuardMiddleware.IsAllowed(new PathString(path)).Should().BeTrue();
    }

    [Theory]
    [InlineData("/vms")]
    [InlineData("/users")]
    [InlineData("/api/vms")]
    [InlineData("/api/users")]
    [InlineData("/api/tokens")]
    [InlineData("/api/guac/shares")]
    [InlineData("/api/x.js")]
    [InlineData("/metrics")]
    [InlineData("/swagger")]
    [InlineData("/hubs/progress")]
    [InlineData("/guacamole")]
    public void IsAllowed_RejectsEverythingElse(string path)
    {
        VmHostPathGuardMiddleware.IsAllowed(new PathString(path)).Should().BeFalse();
    }
}
