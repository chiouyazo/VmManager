using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VmManager.Agent.Features.Events;
using VmManager.Agent.Features.Pools;
using VmManager.Agent.Services;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Catalog.Shared;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class SecurityEnvironmentTests : IntegrationTestBase
{
    public SecurityEnvironmentTests(AgentFixture fixture)
        : base(fixture) { }

    private static readonly string[] EnvPermissions =
    [
        Permission.TestEnvManage,
        Permission.VmViewOwn,
    ];

    [Fact]
    public async Task Key_matching_a_foreign_vm_name_is_rejected_and_the_vm_survives()
    {
        string victim = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner: victim);
        string attacker = NewUser(EnvPermissions);

        HttpStatusCode status = await StatusOfAsync(() =>
            ClientFor(attacker)
                .Environments.ProvisionAsync(
                    new EnvironmentProvisionRequest { Key = vm.ToUpperInvariant() }
                )
        );

        status.Should().Be(HttpStatusCode.Conflict);
        (await Admin.Vms.ListAsync()).Should().Contain(v => v.Name == vm);
        (await Admin.Vms.GetAsync(vm)).Owner.Should().Be(victim);
    }

    [Fact]
    public async Task Keys_that_sanitize_to_the_same_vm_name_do_not_take_over_each_other()
    {
        string prefix = Fx.UniqueName("coll");
        string alice = NewUser(EnvPermissions);
        string bob = NewUser(EnvPermissions);
        await ProvisionAsync(ClientFor(alice), prefix + " one");

        HttpStatusCode status = await StatusOfAsync(() =>
            ClientFor(bob)
                .Environments.ProvisionAsync(
                    new EnvironmentProvisionRequest { Key = prefix + "-one" }
                )
        );

        status.Should().Be(HttpStatusCode.Conflict);
        (await Admin.Environments.GetAsync(prefix + " one")).Owner.Should().Be(alice);
    }

    [Fact]
    public async Task Replacing_ones_own_environment_still_works()
    {
        string alice = NewUser(EnvPermissions);
        EnvironmentView first = await ProvisionAsync(ClientFor(alice));

        EnvironmentView second = await ProvisionAsync(ClientFor(alice), first.Key);

        second.Status.Should().Be(EnvironmentStatus.Ready);
    }

    [Fact]
    public async Task Non_admin_environment_requests_are_limited_in_size_and_networks()
    {
        string alice = NewUser(EnvPermissions);

        HttpStatusCode tooBig = await StatusOfAsync(() =>
            ClientFor(alice)
                .Environments.ProvisionAsync(
                    new EnvironmentProvisionRequest
                    {
                        Key = Fx.UniqueName("big"),
                        MemoryMb = 10_000_000,
                    }
                )
        );
        HttpStatusCode badNic = await StatusOfAsync(() =>
            ClientFor(alice)
                .Environments.ProvisionAsync(
                    new EnvironmentProvisionRequest
                    {
                        Key = Fx.UniqueName("nic"),
                        Networks = [new VmNetworkSpec { Bridge = "vmbr0,firewall=0" }],
                    }
                )
        );

        tooBig.Should().Be(HttpStatusCode.BadRequest);
        badNic.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Provisioning_flushes_the_guest_file_system_before_the_ready_snapshot()
    {
        EnvironmentView env = await ProvisionAsync(Admin);

        Resolve<EnvironmentProvisioner>().FlushCount(env.VmName).Should().BeGreaterThanOrEqualTo(1);
    }
}

public sealed class SecurityGuestTests : IntegrationTestBase
{
    public SecurityGuestTests(AgentFixture fixture)
        : base(fixture) { }

    private async Task<HttpStatusCode> ExecAsync(string vm, string script = "echo hi")
    {
        HttpResponseMessage response = await SendJsonAsync(
            Http(),
            HttpMethod.Post,
            $"/api/vms/{vm}/exec",
            new { script, wait = false }
        );
        return response.StatusCode;
    }

    [Fact]
    public async Task Exec_is_refused_for_addresses_outside_the_guest_subnets()
    {
        string vm = await CreateVmAsync();
        Fx.Ips.Set(vm, "8.8.8.8");

        (await ExecAsync(vm)).Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Loopback_guests_need_the_explicit_setting()
    {
        string vm = await CreateVmAsync();
        using (ChangeSettings(s => s.Security!.AllowLoopbackGuests = false))
            (await ExecAsync(vm)).Should().Be(HttpStatusCode.Conflict);

        (await ExecAsync(vm)).Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Link_local_addresses_are_never_used()
    {
        string vm = await CreateVmAsync();
        Fx.Ips.Set(vm, "169.254.169.254");

        (await ExecAsync(vm)).Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Default_guest_password_is_reported_in_the_status()
    {
        using SettingsServiceScope _ = ChangeSettings(s =>
            s.DefaultVmPassword = SecuritySettings.DefaultGuestPassword
        );

        string body = await Http().GetStringAsync("/api/status");

        body.Should().Contain("DefaultVmPassword");
    }

    [Fact]
    public async Task Default_guest_password_can_be_blocked_for_guest_access()
    {
        string vm = await CreateVmAsync();
        using SettingsServiceScope _ = ChangeSettings(s =>
        {
            s.DefaultVmPassword = SecuritySettings.DefaultGuestPassword;
            s.Security!.RequireGuestPasswordChange = true;
        });

        (await ExecAsync(vm)).Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Parallel_exec_jobs_are_limited_per_user()
    {
        string vm = await CreateVmAsync();
        using SettingsServiceScope _ = ChangeSettings(s => s.Security!.MaxExecJobsPerUser = 1);

        HttpStatusCode first = await ExecAsync(vm, "Start-Sleep -Seconds 4");
        HttpStatusCode second = await ExecAsync(vm, "echo second");

        first.Should().Be(HttpStatusCode.Accepted);
        second.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Probing_more_than_twenty_ports_is_rejected()
    {
        string vm = await CreateVmAsync();
        string ports = string.Join(",", Enumerable.Range(2000, 25));

        HttpResponseMessage response = await Http()
            .GetAsync($"/api/vms/{vm}/network?probe=true&ports={ports}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Rdp_ready_check_requires_visibility_of_the_vm()
    {
        string vm = await CreateVmAsync();
        string stranger = NewUser(Permission.VmViewOwn);

        (await Http(stranger).GetAsync($"/api/vms/{vm}/rdp-ready"))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rdp_files_use_the_configured_public_host()
    {
        string vm = await CreateVmAsync();
        using SettingsServiceScope _ = ChangeSettings(s =>
            s.Security!.PublicHost = "vm.example.com"
        );
        HttpClient http = Http();

        using HttpRequestMessage request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/vms/{vm}/rdp-file"
        );
        request.Headers.Host = "evil.example";
        string body = await (await http.SendAsync(request)).Content.ReadAsStringAsync();

        body.Should().Contain("vm.example.com").And.NotContain("evil.example");
    }
}

public sealed class SecurityAccessTests : IntegrationTestBase
{
    public SecurityAccessTests(AgentFixture fixture)
        : base(fixture) { }

    private async Task<AppSettings> GetSettingsAsync(HttpClient http) =>
        (await http.GetFromJsonAsync<AppSettings>("/api/settings", Json))!;

    private static Task<HttpResponseMessage> PutSettingsAsync(
        HttpClient http,
        AppSettings settings
    ) => SendJsonAsync(http, HttpMethod.Put, "/api/settings", settings);

    private string SettingsUser() =>
        NewUser(
            Permission.VmViewOwn,
            Permission.SettingsView,
            Permission.SettingsEditVmDefaults,
            Permission.SettingsEditScripts,
            Permission.SettingsManageFeeds
        );

    [Fact]
    public async Task Non_admins_cannot_change_smtp_proxmox_or_security_settings()
    {
        using SettingsServiceScope _ = ChangeSettings(_ => { });
        HttpClient http = Http(SettingsUser());

        AppSettings smtp = await GetSettingsAsync(http);
        smtp.SmtpHost = "attacker.example";
        AppSettings security = await GetSettingsAsync(http);
        security.Security!.MaxNicCount = 64;
        AppSettings proxmox = await GetSettingsAsync(http);
        proxmox.Proxmox = new ProxmoxSettings { ApiUrl = "https://attacker:8006" };
        AppSettings tunnel = await GetSettingsAsync(http);
        tunnel.TunnelRegisteredEndpointsOnly = true;
        AppSettings quota = await GetSettingsAsync(http);
        quota.MaxTotalVms = 1;
        AppSettings path = await GetSettingsAsync(http);
        path.LocalVmPath = "C:\\somewhere";

        foreach (AppSettings change in new[] { smtp, security, proxmox, tunnel, quota, path })
            (await PutSettingsAsync(http, change)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Non_admins_keep_their_documented_settings_permissions()
    {
        using SettingsServiceScope _ = ChangeSettings(_ => { });
        HttpClient http = Http(SettingsUser());
        AppSettings settings = await GetSettingsAsync(http);
        settings.DefaultMemoryMb += 128;

        (await PutSettingsAsync(http, settings)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        string viewOnly = NewUser(Permission.VmViewOwn, Permission.SettingsView);
        AppSettings denied = await GetSettingsAsync(Http(viewOnly));
        denied.DefaultMemoryMb += 1;
        (await PutSettingsAsync(Http(viewOnly), denied))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admins_can_change_security_settings_but_invalid_values_are_rejected()
    {
        using SettingsServiceScope _ = ChangeSettings(_ => { });
        AppSettings settings = await GetSettingsAsync(Http());
        settings.Security!.AllowedGuestSubnets = ["not-a-cidr"];

        (await PutSettingsAsync(Http(), settings))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);

        settings.Security.AllowedGuestSubnets = ["10.0.0.0/8"];
        (await PutSettingsAsync(Http(), settings)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Secrets_are_masked_and_survive_a_round_trip()
    {
        using SettingsServiceScope _ = ChangeSettings(s =>
            s.Feeds = [
                new FeedConfiguration
                {
                    Name = "f",
                    Type = FeedType.OCI,
                    Url = "https://registry.example",
                    Password = "feed-secret",
                },
            ]
        );
        AppSettings settings = await GetSettingsAsync(Http());

        settings.Feeds[0].Password.Should().Be("********");
        (await PutSettingsAsync(Http(), settings)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Resolve<SettingsService>().Load().Feeds[0].Password.Should().Be("feed-secret");
    }

    [Fact]
    public async Task Test_email_is_admin_only()
    {
        string user = SettingsUser();

        HttpResponseMessage response = await SendJsonAsync(
            Http(user),
            HttpMethod.Post,
            "/api/settings/test-email",
            new
            {
                toAddress = "a@b.de",
                smtpHost = "127.0.0.1",
                smtpPort = 1,
            }
        );

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Troubleshoot_and_metrics_need_monitoring_view()
    {
        string plain = NewUser(Permission.VmViewOwn);
        string monitor = NewUser(Permission.VmViewOwn, Permission.MonitoringView);
        string scoped = await CreateTokenAsync(null, [Permission.VmViewOwn]);

        (await Http(plain).GetAsync("/api/status/troubleshoot"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        (await Http(plain).GetAsync("/metrics")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Http(bearer: scoped).GetAsync("/metrics"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        (await Http(monitor).GetAsync("/metrics")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Http(plain).GetAsync("/api/monitoring/metrics/host"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        (await Http(monitor).GetAsync("/api/monitoring/metrics/host"))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Tasks_are_only_visible_and_cancellable_by_their_owner()
    {
        string template = await EnsureTemplateAsync();
        string alice = NewUser(Permission.VmViewOwn, Permission.VmCreate);
        string bob = NewUser(Permission.VmViewOwn, Permission.VmCreate);
        TaskAccepted accepted = await ClientFor(alice)
            .Templates.CreateVmAsync(
                template,
                new CreateVmFromTemplateRequest { Name = Fx.UniqueName("vm") }
            );

        string bobList = await Http(bob).GetStringAsync("/api/status/tasks");
        string aliceList = await Http(alice).GetStringAsync("/api/status/tasks");
        HttpResponseMessage cancel = await Http(bob)
            .PostAsync($"/api/status/tasks/{accepted.TaskId}/cancel", null);

        bobList.Should().NotContain(accepted.TaskId);
        aliceList.Should().Contain(accepted.TaskId);
        cancel.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Http(bob).GetAsync($"/api/tasks/{accepted.TaskId}"))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Sharing_metadata_and_events_require_a_view_scope()
    {
        string vm = await CreateVmAsync();
        string token = await CreateTokenAsync(null, [Permission.SnapshotCreate]);
        HttpClient http = Http(bearer: token);

        (await http.GetAsync($"/api/vms/{vm}/sharing"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        (await http.GetAsync($"/api/vms/{vm}/metadata"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        (await http.GetAsync("/api/events/recent"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        (await Http().GetAsync($"/api/vms/{vm}/sharing")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Registered_only_tunnels_cannot_be_widened_by_owners()
    {
        string owner = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner: owner);
        using SettingsServiceScope _ = ChangeSettings(s => s.TunnelRegisteredEndpointsOnly = true);
        object body = new
        {
            endpoints = new[]
            {
                new
                {
                    name = "db",
                    port = 5432,
                    protocol = "tcp",
                },
            },
        };

        HttpResponseMessage byOwner = await SendJsonAsync(
            Http(owner),
            HttpMethod.Put,
            $"/api/vms/{vm}/endpoints",
            body
        );
        HttpResponseMessage byAdmin = await SendJsonAsync(
            Http(),
            HttpMethod.Put,
            $"/api/vms/{vm}/endpoints",
            body
        );

        byOwner.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        byAdmin.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Effective_permissions_reflect_token_scopes()
    {
        string vm = await CreateVmAsync();
        string token = await CreateTokenAsync(null, [Permission.VmViewOwn, Permission.VmViewAll]);

        VmInstance seen = await ClientWithToken(token).Vms.GetAsync(vm);

        seen.EffectivePermissions.Should()
            .BeEquivalentTo([Permission.VmViewOwn, Permission.VmViewAll]);
    }

    [Fact]
    public async Task Users_manage_holders_cannot_escalate_to_admin()
    {
        string manager = NewUser(Permission.UsersManage, Permission.VmViewOwn);
        string target = NewUser(Permission.VmViewOwn);
        HttpClient http = Http(manager);

        HttpResponseMessage makeAdmin = await SendJsonAsync(
            http,
            HttpMethod.Put,
            $"/api/users/{Uri.EscapeDataString(target)}/permissions",
            new { permissions = new[] { Permission.VmViewOwn }, isAdmin = true }
        );
        HttpResponseMessage resetAdmin = await SendJsonAsync(
            http,
            HttpMethod.Put,
            "/api/users/admin/password",
            new { newPassword = "Takeover-pw-123!" }
        );
        HttpResponseMessage createAdmin = await SendJsonAsync(
            http,
            HttpMethod.Post,
            "/api/users",
            new
            {
                username = "root2",
                password = "Takeover-pw-123!",
                permissions = Array.Empty<string>(),
                isAdmin = true,
            }
        );

        makeAdmin.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        resetAdmin.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        createAdmin.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}

public sealed class SecurityAuthTests : IntegrationTestBase
{
    public SecurityAuthTests(AgentFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Anonymous_clients_cannot_negotiate_the_progress_hub()
    {
        using HttpClient anonymous = Fx.Factory.CreateClient();

        HttpResponseMessage response = await anonymous.PostAsync(
            "/hubs/progress/negotiate?negotiateVersion=1",
            null
        );
        HttpResponseMessage authed = await Http()
            .PostAsync("/hubs/progress/negotiate?negotiateVersion=1", null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        authed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Cross_origin_requests_get_no_credentialed_cors_headers_unless_allowed()
    {
        HttpClient http = Http();
        using HttpRequestMessage evil = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        evil.Headers.Add("Origin", "https://evil.example");
        HttpResponseMessage denied = await http.SendAsync(evil);

        using SettingsServiceScope _ = ChangeSettings(s =>
            s.Security!.AllowedOrigins = ["https://tool.example"]
        );
        using HttpRequestMessage good = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        good.Headers.Add("Origin", "https://tool.example");
        HttpResponseMessage allowed = await http.SendAsync(good);

        denied.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
        allowed
            .Headers.GetValues("Access-Control-Allow-Origin")
            .Should()
            .Contain("https://tool.example");
        allowed.Headers.GetValues("Access-Control-Allow-Credentials").Should().Contain("true");
    }

    [Fact]
    public async Task Login_cookie_is_same_site_strict()
    {
        string user = NewUser(Permission.VmViewOwn);
        using HttpClient client = Fx.Factory.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
        );

        HttpResponseMessage response = await client.PostAsync(
            "/auth/login",
            new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["username"] = user,
                    ["password"] = AgentFixture.UserPassword,
                }
            )
        );

        response
            .Headers.GetValues("Set-Cookie")
            .Should()
            .Contain(c => c.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Plain_http_is_redirected_when_https_is_required()
    {
        using SettingsServiceScope _ = ChangeSettings(s => s.Security!.RequireHttps = true);
        using HttpClient client = Fx.Factory.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
        );

        HttpResponseMessage get = await client.GetAsync("/api/status");
        HttpResponseMessage post = await client.PostAsync("/api/status", null);
        HttpResponseMessage health = await client.GetAsync("/health");

        ((int)get.StatusCode).Should().BeInRange(300, 399);
        get.Headers.Location!.Scheme.Should().Be("https");
        post.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        health.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Repeated_failed_logins_are_throttled()
    {
        string user = NewUser(Permission.VmViewOwn);
        using SettingsServiceScope _ = ChangeSettings(s =>
        {
            s.Security!.MaxFailedLogins = 3;
            s.Security.LoginLockoutMinutes = 5;
        });
        HttpClient bad = Track(Fx.CreateHttp(user, "wrong-password-1"));

        for (int i = 0; i < 3; i++)
            (await bad.GetAsync("/api/auth/me"))
                .StatusCode.Should()
                .Be(HttpStatusCode.Unauthorized);

        HttpResponseMessage locked = await bad.GetAsync("/api/auth/me");
        HttpResponseMessage lockedGood = await Http(user).GetAsync("/api/auth/me");

        locked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        locked.Headers.RetryAfter.Should().NotBeNull();
        lockedGood.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await Http().GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Password_policy_applies_to_changes_and_user_creation()
    {
        string user = NewUser(Permission.VmViewOwn);

        HttpResponseMessage own = await SendJsonAsync(
            Http(user),
            HttpMethod.Put,
            "/api/auth/password",
            new { currentPassword = AgentFixture.UserPassword, newPassword = "short" }
        );
        HttpResponseMessage create = await SendJsonAsync(
            Http(),
            HttpMethod.Post,
            "/api/users",
            new
            {
                username = "new@example.com",
                password = "short",
                permissions = Array.Empty<string>(),
                isAdmin = false,
            }
        );
        HttpResponseMessage reset = await SendJsonAsync(
            Http(),
            HttpMethod.Put,
            $"/api/users/{Uri.EscapeDataString(user)}/password",
            new { newPassword = "short" }
        );

        own.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        create.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        reset.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void Secrets_are_not_stored_in_clear_text_and_the_bootstrap_file_is_gone()
    {
        string usersJson = File.ReadAllText(Path.Combine(Fx.DataDir, "users.json"));

        usersJson.Should().Contain("\"NtHash\": \"enc:v1:");
        File.Exists(Path.Combine(Fx.DataDir, "api-credentials.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task Webhook_secrets_are_encrypted_at_rest()
    {
        WebhookSubscription hook = await Admin.Webhooks.CreateAsync(
            new CreateWebhookRequest
            {
                Url = "http://127.0.0.1:9/x",
                Secret = "plain-text-secret-value",
            }
        );
        try
        {
            string file = File.ReadAllText(Path.Combine(Fx.DataDir, "webhooks.json"));

            file.Should().NotContain("plain-text-secret-value").And.Contain("enc:v1:");
        }
        finally
        {
            await Admin.Webhooks.DeleteAsync(hook.Id);
        }
    }
}

public sealed class SecurityWebhookTests : IntegrationTestBase
{
    public SecurityWebhookTests(AgentFixture fixture)
        : base(fixture) { }

    private const string Secret = "a-long-enough-secret";

    private Task<HttpResponseMessage> CreateAsync(
        HttpClient http,
        string url,
        string? secret = Secret
    ) => SendJsonAsync(http, HttpMethod.Post, "/api/webhooks", new { url, secret });

    [Fact]
    public async Task A_secret_is_required()
    {
        (await CreateAsync(Http(), "http://127.0.0.1:9/x", null))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await CreateAsync(Http(), "http://127.0.0.1:9/x", "short"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Internal_targets_are_blocked_unless_allowed()
    {
        using (ChangeSettings(s => s.Security!.AllowPrivateWebhookTargets = false))
        {
            (await CreateAsync(Http(), "http://127.0.0.1:9/x"))
                .StatusCode.Should()
                .Be(HttpStatusCode.BadRequest);
            (await CreateAsync(Http(), "http://10.1.2.3/x"))
                .StatusCode.Should()
                .Be(HttpStatusCode.BadRequest);
            (await CreateAsync(Http(), "http://localhost/x"))
                .StatusCode.Should()
                .Be(HttpStatusCode.BadRequest);
        }
        using (ChangeSettings(s => s.Security!.AllowPrivateWebhookTargets = true))
        {
            (await CreateAsync(Http(), "http://169.254.169.254/x"))
                .StatusCode.Should()
                .Be(HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task Webhooks_are_only_listed_and_deletable_by_their_owner()
    {
        string alice = NewUser(Permission.WebhookManage, Permission.VmViewOwn);
        string bob = NewUser(Permission.WebhookManage, Permission.VmViewOwn);
        HttpResponseMessage created = await CreateAsync(Http(alice), "http://127.0.0.1:9/x");
        WebhookSubscription hook = (await ReadAsync<WebhookSubscription>(created));

        string bobList = await Http(bob).GetStringAsync("/api/webhooks");
        HttpResponseMessage bobDelete = await Http(bob).DeleteAsync($"/api/webhooks/{hook.Id}");
        string adminList = await Http().GetStringAsync("/api/webhooks");

        bobList.Should().NotContain(hook.Id);
        bobDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        adminList.Should().Contain(hook.Id);
        (await Http(alice).DeleteAsync($"/api/webhooks/{hook.Id}"))
            .StatusCode.Should()
            .Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public void Deliveries_are_limited_to_events_the_owner_may_see()
    {
        string owner = Fx.CreateUser(permissions: [Permission.WebhookManage, Permission.VmViewOwn]);
        WebhookDispatcher dispatcher = Fx
            .Services.GetServices<IHostedService>()
            .OfType<WebhookDispatcher>()
            .Single();
        WebhookRecord record = new WebhookRecord
        {
            Subscription = new WebhookSubscription { Owner = owner },
        };
        VmEvent own = new VmEvent
        {
            Type = "vm.state",
            VmName = "a",
            Owner = owner,
        };
        VmEvent foreign = new VmEvent
        {
            Type = "vm.state",
            VmName = "b",
            Owner = "someone@else.de",
        };

        dispatcher.CanReceive(record, own).Should().BeTrue();
        dispatcher.CanReceive(record, foreign).Should().BeFalse();
        record.OwnerSeesAllEvents = true;
        dispatcher.CanReceive(record, foreign).Should().BeTrue();
    }
}

public sealed class SecurityCatalogTests : IntegrationTestBase
{
    public SecurityCatalogTests(AgentFixture fixture)
        : base(fixture) { }

    private string Extracted => Path.Combine(Fx.DataDir, "vms", "extracted", "test-image");

    private Task<HttpResponseMessage> CreateVmRequestAsync(
        string user,
        string folder,
        string name
    ) =>
        SendJsonAsync(
            Http(user),
            HttpMethod.Post,
            "/api/catalog/create-vm",
            new
            {
                extractedFolder = folder,
                name,
                memoryMb = 1024,
                cpuCount = 1,
            }
        );

    [Fact]
    public async Task Create_vm_only_accepts_folders_inside_the_extracted_directory()
    {
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);

        (await CreateVmRequestAsync(user, @"C:\Windows", Fx.UniqueName("vm")))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await CreateVmRequestAsync(
                user,
                Path.Combine(Extracted, "..", "..", ".."),
                Fx.UniqueName("vm")
            )
        )
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await CreateVmRequestAsync(
                user,
                Path.Combine(Fx.DataDir, "vms", "extracted"),
                Fx.UniqueName("vm")
            )
        )
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await CreateVmRequestAsync(user, Extracted, Fx.UniqueName("vm")))
            .StatusCode.Should()
            .Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Create_vm_validates_the_name_on_the_server()
    {
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);

        (await CreateVmRequestAsync(user, Extracted, "bad name"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await CreateVmRequestAsync(user, Extracted, "bad\n"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await CreateVmRequestAsync(user, Extracted, "../x"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Create_vm_cannot_take_over_an_existing_vm()
    {
        string existing = await CreateVmAsync();
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);

        (await CreateVmRequestAsync(user, Extracted, existing))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Deleting_local_images_cannot_escape_the_extracted_directory()
    {
        string sibling = Path.Combine(Fx.DataDir, "vms", "extracted-evil");
        Directory.CreateDirectory(sibling);

        HttpResponseMessage response = await Http()
            .DeleteAsync("/api/catalog/local?path=" + Uri.EscapeDataString(sibling));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Directory.Exists(sibling).Should().BeTrue();
    }
}

public sealed class SecurityTemplateTests : IntegrationTestBase
{
    public SecurityTemplateTests(AgentFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Nic_specs_with_injected_options_are_rejected_even_for_admins()
    {
        string template = await EnsureTemplateAsync();

        foreach (
            VmNetworkSpec spec in new[]
            {
                new VmNetworkSpec { Bridge = "vmbr0,firewall=0" },
                new VmNetworkSpec { Model = "virtio,bridge=vmbr9" },
                new VmNetworkSpec { VlanTag = 9999 },
            }
        )
        {
            HttpStatusCode status = await StatusOfAsync(() =>
                Admin.Templates.CreateVmAsync(
                    template,
                    new CreateVmFromTemplateRequest
                    {
                        Name = Fx.UniqueName("vm"),
                        Networks = [spec],
                    }
                )
            );
            status.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task Only_admins_may_leave_the_bridge_allowlist()
    {
        string template = await EnsureTemplateAsync();
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);
        CreateVmFromTemplateRequest Request() =>
            new CreateVmFromTemplateRequest
            {
                Name = Fx.UniqueName("vm"),
                Networks = [new VmNetworkSpec { Bridge = "vmbr77" }],
            };

        (await StatusOfAsync(() => ClientFor(user).Templates.CreateVmAsync(template, Request())))
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (await StatusOfAsync(() => Admin.Templates.CreateVmAsync(template, Request())))
            .Should()
            .Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Non_admins_are_capped_in_memory_cpu_and_ttl()
    {
        string template = await EnsureTemplateAsync();
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);
        using SettingsServiceScope _ = ChangeSettings(s => s.MaxEnvTtlMinutes = 60);

        (
            await StatusOfAsync(() =>
                ClientFor(user)
                    .Templates.CreateVmAsync(
                        template,
                        new CreateVmFromTemplateRequest
                        {
                            Name = Fx.UniqueName("vm"),
                            MemoryMb = 10_000_000,
                        }
                    )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                ClientFor(user)
                    .Templates.CreateVmAsync(
                        template,
                        new CreateVmFromTemplateRequest
                        {
                            Name = Fx.UniqueName("vm"),
                            CpuCount = 1000,
                        }
                    )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);

        string name = Fx.UniqueName("vm");
        TaskAccepted accepted = await ClientFor(user)
            .Templates.CreateVmAsync(
                template,
                new CreateVmFromTemplateRequest { Name = name, TtlMinutes = 100_000 }
            );
        await Admin.Tasks.WaitAsync(
            accepted.TaskId,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100)
        );
        VmInstance vm = await Admin.Vms.GetAsync(name);

        vm.ExpiresAt.Should().BeBefore(DateTime.UtcNow.AddMinutes(61));
    }

    [Fact]
    public async Task Templates_can_only_be_deleted_by_their_creator_or_an_admin()
    {
        string creator = NewUser(Permission.TemplateManage, Permission.VmViewOwn);
        string other = NewUser(Permission.TemplateManage, Permission.VmViewOwn);
        string source = await CreateVmAsync(owner: creator);
        string name = Fx.UniqueName("tpl");
        TaskAccepted accepted = await ClientFor(creator)
            .Templates.CreateAsync(new CreateTemplateRequest { SourceVm = source, Name = name });
        await Admin.Tasks.WaitAsync(
            accepted.TaskId,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100)
        );

        (await StatusOfAsync(() => ClientFor(other).Templates.DeleteAsync(name)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => ClientFor(creator).Templates.DeleteAsync(name)))
            .Should()
            .Be(HttpStatusCode.OK);
    }
}

public sealed class SecurityTunnelTests : IntegrationTestBase
{
    public SecurityTunnelTests(AgentFixture fixture)
        : base(fixture) { }

    private sealed class Echo : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener =
            new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);

        public Echo()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        System.Net.Sockets.TcpClient c = await _listener.AcceptTcpClientAsync();
                        _ = Task.Run(async () =>
                        {
                            using (c)
                            {
                                byte[] buf = new byte[4096];
                                int n;
                                try
                                {
                                    while ((n = await c.GetStream().ReadAsync(buf)) > 0)
                                        await c.GetStream().WriteAsync(buf.AsMemory(0, n));
                                }
                                catch (IOException) { }
                            }
                        });
                    }
                }
                catch (Exception ex)
                    when (ex is ObjectDisposedException or System.Net.Sockets.SocketException) { }
            });
        }

        public int Port { get; }

        public void Dispose() => _listener.Stop();
    }

    private static async Task<bool> ClosedWithinAsync(WebSocket socket, TimeSpan timeout)
    {
        using CancellationTokenSource cts = new CancellationTokenSource(timeout);
        byte[] buffer = new byte[16];
        try
        {
            while (true)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, cts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                    return true;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (WebSocketException)
        {
            return true;
        }
    }

    [Fact]
    public async Task Tunnels_to_addresses_outside_the_guest_subnets_are_refused()
    {
        using Echo echo = new Echo();
        string vm = await CreateVmAsync();
        Fx.Ips.Set(vm, "8.8.8.8");

        Func<Task> act = () => Admin.Tunnel.OpenAsync(vm, echo.Port);

        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task Concurrent_tunnels_are_limited_per_user()
    {
        using Echo echo = new Echo();
        string vm = await CreateVmAsync();
        using SettingsServiceScope _ = ChangeSettings(s => s.Security!.MaxTunnelsPerUser = 1);

        using WebSocket first = await Admin.Tunnel.OpenAsync(vm, echo.Port);
        Func<Task> second = () => Admin.Tunnel.OpenAsync(vm, echo.Port);

        await second.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task Idle_tunnels_are_closed()
    {
        using Echo echo = new Echo();
        string vm = await CreateVmAsync();
        using SettingsServiceScope _ = ChangeSettings(s =>
            s.Security!.TunnelIdleTimeoutSeconds = 1
        );

        using WebSocket socket = await Admin.Tunnel.OpenAsync(vm, echo.Port);

        (await ClosedWithinAsync(socket, TimeSpan.FromSeconds(15))).Should().BeTrue();
    }

    [Fact]
    public async Task Revoking_the_token_closes_open_tunnels()
    {
        using Echo echo = new Echo();
        string vm = await CreateVmAsync();
        CreateApiTokenResponse created = await Admin.Tokens.CreateAsync(
            new CreateApiTokenRequest { Name = "tunnel-" + Guid.NewGuid().ToString("N")[..6] }
        );
        using WebSocket socket = await ClientWithToken(created.Token)
            .Tunnel.OpenAsync(vm, echo.Port);

        await Admin.Tokens.RevokeAsync(created.Info.Id);

        (await ClosedWithinAsync(socket, TimeSpan.FromSeconds(20))).Should().BeTrue();
    }

    [Fact]
    public async Task Cross_origin_websocket_upgrades_are_rejected()
    {
        using Echo echo = new Echo();
        string vm = await CreateVmAsync();
        WebSocketClient client = Fx.Factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{AgentFixture.AdminUser}:{AgentFixture.AdminPassword}")
                )
            ).ToString();
            request.Headers["Origin"] = "https://evil.example";
        };

        Func<Task> act = () =>
            client.ConnectAsync(
                new Uri($"ws://localhost/api/vms/{vm}/tunnel?port={echo.Port}"),
                CancellationToken.None
            );

        await act.Should().ThrowAsync<Exception>();
    }
}

public sealed class SecurityPoolTests : IntegrationTestBase, IAsyncLifetime
{
    private readonly List<string> _poolIds = [];

    public SecurityPoolTests(AgentFixture fixture)
        : base(fixture) { }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (string id in _poolIds)
            await StatusOfAsync(() => Admin.Pools.DeleteAsync(id));
    }

    private async Task<PoolDefinition> NewPoolAsync(
        int target,
        Action<PoolDefinition>? configure = null
    )
    {
        PoolDefinition pool = new PoolDefinition
        {
            Id = Fx.UniqueName("sp"),
            Name = "sec pool",
            Template = await EnsureTemplateAsync(),
            TargetSize = target,
            MemoryMb = 1024,
            CpuCount = 1,
        };
        configure?.Invoke(pool);
        PoolDefinition created = await Admin.Pools.CreateAsync(pool);
        _poolIds.Add(created.Id);
        return created;
    }

    private Task WaitReadyAsync(string id, int ready) =>
        AgentFixture.UntilAsync(
            async () => (await Admin.Pools.GetMetricsAsync(id)).Ready >= ready,
            40,
            $"pool {id} not ready"
        );

    [Fact]
    public async Task A_rejected_claim_does_not_consume_the_vm_or_change_its_owner()
    {
        PoolDefinition pool = await NewPoolAsync(1);
        await WaitReadyAsync(pool.Id, 1);
        string user = NewUser(Permission.PoolClaim, Permission.VmViewOwn);
        VmOwnershipService ownership = Resolve<VmOwnershipService>();
        string vm = (await Admin.Pools.GetVmsAsync(pool.Id)).Single().VmName;
        string before = ownership.GetOwner(vm);

        HttpStatusCode badLabel = await StatusOfAsync(() =>
            ClientFor(user)
                .Pools.ClaimAsync(
                    pool.Id,
                    new ClaimPoolRequest { Labels = new() { ["a=b"] = "x" } }
                )
        );
        HttpStatusCode badTtl = await StatusOfAsync(() =>
            ClientFor(user).Pools.ClaimAsync(pool.Id, new ClaimPoolRequest { TtlMinutes = -5 })
        );

        badLabel.Should().Be(HttpStatusCode.BadRequest);
        badTtl.Should().Be(HttpStatusCode.BadRequest);
        (await Admin.Pools.GetMetricsAsync(pool.Id)).Ready.Should().Be(1);
        ownership.GetOwner(vm).Should().Be(before);
    }

    [Fact]
    public async Task Ready_vms_older_than_the_max_age_are_replaced()
    {
        PoolDefinition pool = await NewPoolAsync(1, p => p.MaxAgeMinutes = 30);
        await WaitReadyAsync(pool.Id, 1);
        PoolService service = Resolve<PoolService>();
        PoolStore store = Resolve<PoolStore>();
        string old = service.GetVms(pool.Id).Single().VmName;
        store.MutateVms(all =>
        {
            all.First(v => v.VmName == old).ReadyAt = DateTime.UtcNow.AddHours(-3);
            return 0;
        });

        await service.ReplenishAsync(CancellationToken.None);
        await service.WaitForIdleAsync();

        service.GetVms(pool.Id).Should().NotContain(v => v.VmName == old);
        (await Admin.Vms.ListAsync()).Should().NotContain(v => v.Name == old);
        await WaitReadyAsync(pool.Id, 1);
    }

    [Fact]
    public async Task Idle_pools_stop_refilling_and_drop_their_ready_vms()
    {
        PoolDefinition pool = await NewPoolAsync(1, p => p.IdleTtlMinutes = 10);
        await WaitReadyAsync(pool.Id, 1);
        PoolService service = Resolve<PoolService>();
        service.MarkDemandForTests(pool.Id, DateTime.UtcNow.AddHours(-1));

        await service.ReplenishAsync(CancellationToken.None);
        await service.WaitForIdleAsync();
        await service.ReplenishAsync(CancellationToken.None);
        await service.WaitForIdleAsync();

        service.GetVms(pool.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task Deleting_a_pool_removes_ready_and_warming_vms()
    {
        PoolDefinition pool = await NewPoolAsync(2);
        string prefix = pool.Id;

        await Admin.Pools.DeleteAsync(pool.Id);

        await AgentFixture.UntilAsync(
            async () =>
                !(await Admin.Vms.ListAsync()).Any(v =>
                    v.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ),
            30,
            "pool VMs were not removed"
        );
        Resolve<PoolStore>().GetVms(pool.Id).Should().BeEmpty();
    }
}
