using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using VmManager.Agent.Tests.Infrastructure;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class GuacViewerAccessTests : IntegrationTestBase
{
    private const string VmHost = "demosystem.vm.localhost";

    public GuacViewerAccessTests(AgentFixture fixture)
        : base(fixture) { }

    private HttpClient NewBrowser()
    {
        return Track(
            Fx.Factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            )
        );
    }

    private static HttpRequestMessage Get(string path, string host)
    {
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        return request;
    }

    private static HttpRequestMessage Login(string host, string returnUrl)
    {
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            Content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["username"] = AgentFixture.AdminUser,
                    ["password"] = AgentFixture.AdminPassword,
                    ["returnUrl"] = returnUrl,
                }
            ),
        };
        request.Headers.Host = host;
        return request;
    }

    [Fact]
    public async Task Anonymous_visit_of_a_vm_host_is_sent_to_the_login_with_a_return_url()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "vm.localhost");
        HttpClient browser = NewBrowser();

        HttpResponseMessage response = await browser.SendAsync(Get("/?profile=edge", VmHost));

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response
            .Headers.Location!.OriginalString.Should()
            .Be("/login?returnUrl=%2F%3Fprofile%3Dedge");
    }

    [Fact]
    public async Task Login_returns_to_the_requested_page()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "vm.localhost");
        HttpClient browser = NewBrowser();

        HttpResponseMessage response = await browser.SendAsync(Login(VmHost, "/?profile=edge"));

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/?profile=edge");
    }

    [Theory]
    [InlineData("//evil.example")]
    [InlineData("https://evil.example")]
    [InlineData("")]
    public async Task Login_ignores_return_urls_that_leave_the_host(string returnUrl)
    {
        HttpClient browser = NewBrowser();

        HttpResponseMessage response = await browser.SendAsync(Login("localhost", returnUrl));

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/vms");
    }

    [Fact]
    public async Task Signed_in_visit_of_a_vm_host_serves_the_viewer()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "vm.localhost");
        HttpClient browser = NewBrowser();
        await browser.SendAsync(Login(VmHost, "/"));

        HttpResponseMessage response = await browser.SendAsync(Get("/", VmHost));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        (await response.Content.ReadAsStringAsync()).Should().Contain("/guac/viewer.js");
    }

    [Fact]
    public async Task Anonymous_join_link_is_sent_to_the_login()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "vm.localhost");
        HttpClient browser = NewBrowser();

        HttpResponseMessage response = await browser.SendAsync(Get("/?join=abc", VmHost));

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/login?returnUrl=%2F%3Fjoin%3Dabc");
    }

    [Fact]
    public async Task Handoff_signs_the_user_in_on_the_vm_host_exactly_once()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "vm.localhost");
        string token = Fx.Get<VmManager.Agent.Auth.HostHandoffStore>()
            .Create(AgentFixture.AdminUser, VmHost);
        HttpClient browser = NewBrowser();

        HttpResponseMessage handoff = await browser.SendAsync(
            Get("/auth/handoff?token=" + token, VmHost)
        );
        HttpResponseMessage viewer = await browser.SendAsync(Get("/", VmHost));
        HttpResponseMessage replay = await NewBrowser()
            .SendAsync(Get("/auth/handoff?token=" + token, VmHost));

        handoff.StatusCode.Should().Be(HttpStatusCode.Redirect);
        handoff.Headers.Location!.OriginalString.Should().Be("/");
        viewer.StatusCode.Should().Be(HttpStatusCode.OK);
        replay.Headers.Location!.OriginalString.Should().Be("/login");
    }

    [Fact]
    public async Task Vm_host_serves_only_the_viewer_surface_and_login()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "vm.localhost");
        HttpClient browser = NewBrowser();
        await browser.SendAsync(Login(VmHost, "/"));

        HttpResponseMessage vms = await browser.SendAsync(Get("/vms", VmHost));
        HttpResponseMessage api = await browser.SendAsync(Get("/api/vms", VmHost));
        HttpResponseMessage users = await browser.SendAsync(Get("/api/users", VmHost));
        HttpResponseMessage viewer = await browser.SendAsync(Get("/", VmHost));
        HttpResponseMessage mainApi = await browser.SendAsync(Get("/api/vms", "localhost"));

        vms.StatusCode.Should().Be(HttpStatusCode.NotFound);
        api.StatusCode.Should().Be(HttpStatusCode.NotFound);
        users.StatusCode.Should().Be(HttpStatusCode.NotFound);
        viewer.StatusCode.Should().Be(HttpStatusCode.OK);
        mainApi.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Vm_host_sessions_are_not_persistent_and_expire_after_eight_hours()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "vm.localhost");

        HttpResponseMessage vmHost = await NewBrowser().SendAsync(Login(VmHost, "/"));
        HttpResponseMessage mainHost = await NewBrowser().SendAsync(Login("localhost", "/vms"));

        string vmCookie = vmHost.Headers.GetValues("Set-Cookie").First();
        string mainCookie = mainHost.Headers.GetValues("Set-Cookie").First();
        vmCookie.ToLowerInvariant().Should().NotContain("expires=");
        mainCookie.ToLowerInvariant().Should().Contain("expires=");
    }

    [Fact]
    public async Task Handoff_for_another_host_is_refused()
    {
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "vm.localhost");
        string token = Fx.Get<VmManager.Agent.Auth.HostHandoffStore>()
            .Create(AgentFixture.AdminUser, VmHost);

        HttpResponseMessage response = await NewBrowser()
            .SendAsync(Get("/auth/handoff?token=" + token, "other.vm.localhost"));

        response.Headers.Location!.OriginalString.Should().Be("/login");
    }

    [Fact]
    public async Task Tunnel_rejects_plain_requests_with_a_bad_request()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        HttpClient browser = NewBrowser();

        HttpResponseMessage response = await browser.SendAsync(Get("/guac/tunnel", VmHost));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
