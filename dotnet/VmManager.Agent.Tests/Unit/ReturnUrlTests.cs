using FluentAssertions;
using VmManager.Agent.Auth;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class ReturnUrlTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/vms")]
    [InlineData("/?join=abc")]
    [InlineData("/guac?profile=edge")]
    public void IsLocal_AcceptsPathsOnThisHost(string url)
    {
        ReturnUrl.IsLocal(url).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("vms")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("https://evil.example")]
    [InlineData("/vms\r\nSet-Cookie: x=y")]
    public void IsLocal_RejectsAnythingThatCouldLeaveThisHost(string? url)
    {
        ReturnUrl.IsLocal(url).Should().BeFalse();
    }

    [Fact]
    public void Resolve_FallsBackWhenTheUrlIsNotLocal()
    {
        ReturnUrl.Resolve("//evil.example", "/vms").Should().Be("/vms");
        ReturnUrl.Resolve("/", "/vms").Should().Be("/");
    }

    [Fact]
    public void LoginUrl_EscapesTheReturnTarget()
    {
        ReturnUrl.LoginUrl("/?join=a&b=c").Should().Be("/login?returnUrl=%2F%3Fjoin%3Da%26b%3Dc");
    }
}
