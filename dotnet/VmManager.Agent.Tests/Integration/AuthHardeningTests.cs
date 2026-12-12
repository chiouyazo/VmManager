using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using VmManager.Agent.Tests.Infrastructure;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class AuthHardeningTests : IntegrationTestBase
{
    public AuthHardeningTests(AgentFixture fixture)
        : base(fixture) { }

    private HttpClient Browser() =>
        Track(
            Fx.Factory.CreateClient(
                new WebApplicationFactoryClientOptions
                {
                    HandleCookies = true,
                    AllowAutoRedirect = false,
                }
            )
        );

    private static Task<HttpResponseMessage> PostFormAsync(
        HttpClient http,
        string url,
        Dictionary<string, string> fields,
        Action<HttpRequestMessage>? configure = null
    )
    {
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(fields),
        };
        configure?.Invoke(request);
        return http.SendAsync(request);
    }

    private static Task<HttpResponseMessage> LoginAsync(
        HttpClient http,
        string user,
        string password,
        Action<HttpRequestMessage>? configure = null
    ) =>
        PostFormAsync(
            http,
            "/auth/login",
            new Dictionary<string, string> { ["username"] = user, ["password"] = password },
            configure
        );

    [Fact]
    public async Task Users_manage_holders_cannot_touch_admins_or_grant_what_they_lack()
    {
        string manager = NewUser(Permission.UsersManage, Permission.VmViewOwn);
        string target = NewUser(Permission.VmViewOwn);
        HttpClient http = Http(manager);

        HttpResponseMessage email = await SendJsonAsync(
            http,
            HttpMethod.Put,
            "/api/users/admin/email",
            new { email = "hijack@example.com" }
        );
        HttpResponseMessage invite = await SendJsonAsync(
            http,
            HttpMethod.Post,
            "/api/users/admin/send-invite"
        );
        HttpResponseMessage delete = await SendJsonAsync(
            http,
            HttpMethod.Delete,
            "/api/users/admin"
        );
        HttpResponseMessage grant = await SendJsonAsync(
            http,
            HttpMethod.Put,
            $"/api/users/{Uri.EscapeDataString(target)}/permissions",
            new { permissions = new[] { Permission.VmViewOwn, Permission.VmDelete } }
        );
        HttpResponseMessage create = await SendJsonAsync(
            http,
            HttpMethod.Post,
            "/api/users",
            new
            {
                username = "x@example.com",
                password = "Takeover-pw-123!",
                permissions = new[] { Permission.VmDelete },
                isAdmin = false,
            }
        );

        email.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        invite.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        delete.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        grant.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_can_still_manage_users_over_the_api()
    {
        string target = NewUser(Permission.VmViewOwn);

        HttpResponseMessage grant = await SendJsonAsync(
            Http(),
            HttpMethod.Put,
            $"/api/users/{Uri.EscapeDataString(target)}/permissions",
            new { permissions = new[] { Permission.VmViewOwn, Permission.VmDelete } }
        );

        grant.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Resolve<UserService>()
            .GetByUsername(target)!
            .Permissions.Should()
            .Contain(Permission.VmDelete);
    }

    [Fact]
    public async Task Own_password_change_requires_the_current_password()
    {
        string user = NewUser(Permission.VmViewOwn);
        HttpClient http = Http(user);

        HttpResponseMessage missing = await SendJsonAsync(
            http,
            HttpMethod.Put,
            "/api/auth/password",
            new { newPassword = "Brand-new-pw-123!" }
        );
        HttpResponseMessage wrong = await SendJsonAsync(
            http,
            HttpMethod.Put,
            "/api/auth/password",
            new { currentPassword = "wrong", newPassword = "Brand-new-pw-123!" }
        );
        HttpResponseMessage ok = await SendJsonAsync(
            http,
            HttpMethod.Put,
            "/api/auth/password",
            new { currentPassword = AgentFixture.UserPassword, newPassword = "Brand-new-pw-123!" }
        );

        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        ok.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Resolve<UserService>().ValidateCredentials(user, "Brand-new-pw-123!").Should().BeTrue();
    }

    [Fact]
    public async Task Own_password_cannot_be_changed_with_a_bearer_token()
    {
        string user = NewUser(Permission.VmViewOwn);
        string token = await CreateTokenAsync(user);

        HttpResponseMessage response = await SendJsonAsync(
            Http(bearer: token),
            HttpMethod.Put,
            "/api/auth/password",
            new { currentPassword = AgentFixture.UserPassword, newPassword = "Brand-new-pw-123!" }
        );

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Resolve<UserService>()
            .ValidateCredentials(user, AgentFixture.UserPassword)
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task Users_manage_holders_cannot_reset_their_own_password_without_the_old_one()
    {
        string manager = NewUser(Permission.UsersManage);

        HttpResponseMessage response = await SendJsonAsync(
            Http(manager),
            HttpMethod.Put,
            $"/api/users/{Uri.EscapeDataString(manager)}/password",
            new { newPassword = "Brand-new-pw-123!" }
        );

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Password_reset_invalidates_existing_cookies()
    {
        string user = NewUser(Permission.VmViewOwn);
        HttpClient browser = Browser();
        (await LoginAsync(browser, user, AgentFixture.UserPassword))
            .StatusCode.Should()
            .Be(HttpStatusCode.Redirect);
        (await browser.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        Resolve<UserService>().ChangePassword(user, "Reset-by-admin-123!");

        (await browser.GetAsync("/api/auth/me"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Deleted_users_lose_their_cookie()
    {
        string user = NewUser(Permission.VmViewOwn);
        HttpClient browser = Browser();
        await LoginAsync(browser, user, AgentFixture.UserPassword);

        Resolve<UserService>().DeleteUser(user);

        (await browser.GetAsync("/api/auth/me"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Forced_password_change_confines_the_cookie_session_and_keeps_it_after_the_change()
    {
        string user = NewUser(Permission.VmViewOwn);
        Resolve<UserService>().SetMustChangePassword(user, true);
        HttpClient browser = Browser();

        HttpResponseMessage login = await LoginAsync(browser, user, AgentFixture.UserPassword);
        HttpResponseMessage page = await browser.GetAsync("/vms");
        HttpResponseMessage api = await browser.GetAsync("/api/vms");
        HttpResponseMessage form = await browser.GetAsync("/change-password");

        login.Headers.Location!.OriginalString.Should().Be("/change-password");
        page.StatusCode.Should().Be(HttpStatusCode.Redirect);
        page.Headers.Location!.OriginalString.Should().Be("/change-password");
        api.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        form.StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage wrong = await PostFormAsync(
            browser,
            "/auth/change-password",
            new Dictionary<string, string>
            {
                ["currentPassword"] = "wrong",
                ["newPassword"] = "Brand-new-pw-123!",
                ["confirmPassword"] = "Brand-new-pw-123!",
            }
        );
        HttpResponseMessage mismatch = await PostFormAsync(
            browser,
            "/auth/change-password",
            new Dictionary<string, string>
            {
                ["currentPassword"] = AgentFixture.UserPassword,
                ["newPassword"] = "Brand-new-pw-123!",
                ["confirmPassword"] = "different",
            }
        );
        HttpResponseMessage ok = await PostFormAsync(
            browser,
            "/auth/change-password",
            new Dictionary<string, string>
            {
                ["currentPassword"] = AgentFixture.UserPassword,
                ["newPassword"] = "Brand-new-pw-123!",
                ["confirmPassword"] = "Brand-new-pw-123!",
            }
        );
        HttpResponseMessage me = await browser.GetAsync("/api/auth/me");
        HttpResponseMessage vms = await browser.GetAsync("/api/vms");

        wrong.Headers.Location!.OriginalString.Should().Be("/change-password?error=current");
        mismatch.Headers.Location!.OriginalString.Should().Be("/change-password?error=mismatch");
        ok.Headers.Location!.OriginalString.Should().Be("/vms");
        me.StatusCode.Should().Be(HttpStatusCode.OK);
        vms.StatusCode.Should().Be(HttpStatusCode.OK);
        Resolve<UserService>().ValidateCredentials(user, "Brand-new-pw-123!").Should().BeTrue();
        Resolve<UserService>().GetByUsername(user)!.MustChangePassword.Should().BeFalse();
    }

    [Fact]
    public async Task Cookie_password_change_through_the_api_keeps_the_session()
    {
        string user = NewUser(Permission.VmViewOwn);
        HttpClient browser = Browser();
        await LoginAsync(browser, user, AgentFixture.UserPassword);

        HttpResponseMessage change = await SendJsonAsync(
            browser,
            HttpMethod.Put,
            "/api/auth/password",
            new { currentPassword = AgentFixture.UserPassword, newPassword = "Brand-new-pw-123!" }
        );

        change.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await browser.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Logout_is_post_only()
    {
        string user = NewUser(Permission.VmViewOwn);
        HttpClient browser = Browser();
        await LoginAsync(browser, user, AgentFixture.UserPassword);

        HttpResponseMessage get = await browser.GetAsync("/auth/logout");
        (await browser.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        HttpResponseMessage post = await PostFormAsync(
            browser,
            "/auth/logout",
            new Dictionary<string, string>()
        );

        get.StatusCode.Should().BeOneOf(HttpStatusCode.MethodNotAllowed, HttpStatusCode.NotFound);
        post.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await browser.GetAsync("/api/auth/me"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Cross_site_form_posts_are_rejected()
    {
        string user = NewUser(Permission.VmViewOwn);
        HttpClient browser = Browser();

        HttpResponseMessage fetchSite = await LoginAsync(
            browser,
            user,
            AgentFixture.UserPassword,
            r => r.Headers.Add("Sec-Fetch-Site", "cross-site")
        );
        HttpResponseMessage origin = await LoginAsync(
            browser,
            user,
            AgentFixture.UserPassword,
            r => r.Headers.Add("Origin", "https://evil.example")
        );
        HttpResponseMessage sameOrigin = await LoginAsync(
            browser,
            user,
            AgentFixture.UserPassword,
            r => r.Headers.Add("Sec-Fetch-Site", "same-origin")
        );
        HttpResponseMessage logout = await PostFormAsync(
            browser,
            "/auth/logout",
            new Dictionary<string, string>(),
            r => r.Headers.Add("Sec-Fetch-Site", "cross-site")
        );

        fetchSite.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        origin.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        sameOrigin.StatusCode.Should().Be(HttpStatusCode.Redirect);
        logout.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Security_headers_are_sent()
    {
        HttpResponseMessage response = await Http().GetAsync("/health");

        response.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        response.Headers.GetValues("X-Frame-Options").Should().Contain("DENY");
        response.Headers.GetValues("Referrer-Policy").Should().Contain("no-referrer");
    }

    [Fact]
    public async Task Feed_tests_refuse_internal_targets_unless_private_targets_are_allowed()
    {
        using SettingsServiceScope scope = ChangeSettings(s =>
            s.Security!.AllowPrivateWebhookTargets = false
        );
        object feed = new { type = 0, url = "http://127.0.0.1:9/" };

        HttpResponseMessage test = await SendJsonAsync(
            Http(),
            HttpMethod.Post,
            "/api/settings/feeds/test",
            feed
        );
        HttpResponseMessage discover = await SendJsonAsync(
            Http(),
            HttpMethod.Post,
            "/api/settings/feeds/discover",
            feed
        );

        test.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        discover.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
