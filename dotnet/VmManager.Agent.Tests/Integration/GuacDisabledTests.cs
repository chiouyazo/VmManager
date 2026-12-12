using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using VmManager.Agent.Services.Rdp.WebTunnel;
using VmManager.Agent.Services.Rdp.WebTunnel.Models;
using VmManager.Agent.Tests.Infrastructure;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class GuacDisabledTests : IntegrationTestBase
{
    private const string VmHost = "demosystem.vm.localhost";

    public GuacDisabledTests(AgentFixture fixture)
        : base(fixture) { }

    private HttpClient NewBrowser()
    {
        return Track(
            Fx.Factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            )
        );
    }

    [Fact]
    public void Shipped_configuration_leaves_guac_disabled()
    {
        Fx.Guac.CurrentValue.Mode.Should().Be(GuacdMode.Disabled);
    }

    [Theory]
    [InlineData("/guac")]
    [InlineData("/guac/tunnel")]
    public async Task Guac_endpoints_are_not_found(string path)
    {
        HttpClient admin = Http();

        HttpResponseMessage response = await admin.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Share_endpoints_are_not_found()
    {
        HttpClient admin = Http();

        HttpResponseMessage create = await admin.PostAsJsonAsync(
            "/api/guac/share",
            new ShareRequest("x", false)
        );
        HttpResponseMessage revoke = await SendJsonAsync(
            admin,
            HttpMethod.Delete,
            "/api/guac/share",
            new ShareRevokeRequest("x")
        );

        create.StatusCode.Should().Be(HttpStatusCode.NotFound);
        revoke.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Vm_host_root_is_not_rewritten_to_the_viewer()
    {
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "vm.localhost");
        HttpClient browser = NewBrowser();
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = VmHost;

        HttpResponseMessage response = await browser.SendAsync(request);

        (response.Headers.Location?.OriginalString ?? "")
            .Should()
            .NotContain("returnUrl=%2F", "the guac login redirect must not happen");
        (await response.Content.ReadAsStringAsync()).Should().NotContain("/guac/viewer.js");
    }
}
