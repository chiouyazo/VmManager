using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using VmManager.Agent.Tests.Infrastructure;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class UiSmokeTests : IntegrationTestBase
{
    public UiSmokeTests(AgentFixture fixture)
        : base(fixture) { }

    private async Task<HttpClient> LoginAsync()
    {
        HttpClient http = Track(
            Fx.Factory.CreateClient(
                new WebApplicationFactoryClientOptions
                {
                    HandleCookies = true,
                    AllowAutoRedirect = false,
                }
            )
        );
        using FormUrlEncodedContent form = new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["username"] = AgentFixture.AdminUser,
                ["password"] = AgentFixture.AdminPassword,
            }
        );
        HttpResponseMessage response = await http.PostAsync("/auth/login", form);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        return http;
    }

    [Theory]
    [InlineData("/vms", "My VMs")]
    [InlineData("/test-environments", "Test Environments")]
    [InlineData("/tokens", "API Tokens")]
    [InlineData("/templates", "VM Templates")]
    [InlineData("/pools", "Warm Pools")]
    [InlineData("/profiles", "Shell Profiles")]
    [InlineData("/events", "Events")]
    public async Task Pages_render_for_an_admin(string path, string title)
    {
        HttpClient http = await LoginAsync();

        HttpResponseMessage response = await http.GetAsync(path);
        string html = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        html.Should().Contain(title);
    }

    [Fact]
    public async Task Navigation_offers_the_new_pages()
    {
        HttpClient http = await LoginAsync();

        string html = await (await http.GetAsync("/vms")).Content.ReadAsStringAsync();

        html.Should()
            .Contain("href=\"/tokens\"")
            .And.Contain("href=\"/templates\"")
            .And.Contain("href=\"/pools\"")
            .And.Contain("href=\"/profiles\"")
            .And.Contain("href=\"/events\"");
    }

    [Fact]
    public async Task Pages_require_a_login()
    {
        HttpClient anonymous = Track(
            Fx.Factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            )
        );

        HttpResponseMessage response = await anonymous.GetAsync("/tokens");

        response
            .StatusCode.Should()
            .NotBe(HttpStatusCode.OK, because: "pages need a signed-in user");
    }
}
