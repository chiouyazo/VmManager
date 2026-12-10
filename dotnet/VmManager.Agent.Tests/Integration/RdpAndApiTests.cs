using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class RdpProfileTests : IntegrationTestBase, IAsyncLifetime
{
    private readonly List<string> _profiles = [];

    public RdpProfileTests(AgentFixture fixture)
        : base(fixture) { }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (string id in _profiles)
            await StatusOfAsync(() => Admin.Profiles.DeleteAsync(id));
    }

    private async Task<ShellProfile> NewProfileAsync(Action<ShellProfile>? configure = null)
    {
        ShellProfile profile = new ShellProfile
        {
            Id = Fx.UniqueName("p"),
            Name = "STEPS",
            Mode = RdpMode.Shell,
            Program = @"C:\Program Files (x86)\STEPS\Steps.exe",
            Arguments = "/x",
            WorkingDirectory = @"C:\STEPS",
        };
        configure?.Invoke(profile);
        ShellProfile saved = await Admin.Profiles.CreateAsync(profile);
        _profiles.Add(saved.Id);
        return saved;
    }

    private async Task<string> RdpAsync(string vm, string query, string? user = null)
    {
        HttpClient http = Http(user);
        HttpResponseMessage response = await http.GetAsync($"/api/vms/{vm}/rdp-file{query}");
        response
            .StatusCode.Should()
            .Be(HttpStatusCode.OK, because: await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/x-rdp");
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task Desktop_mode_returns_the_proxy_address_and_vm_login()
    {
        string vm = await CreateVmAsync();

        string file = await RdpAsync(vm, "?mode=desktop");

        file.Should()
            .Contain("full address:s:localhost:")
            .And.Contain($"username:s:{vm}:{AgentFixture.AdminUser}");
        file.Should()
            .Contain("prompt for credentials:i:0")
            .And.NotContain("alternate shell")
            .And.NotContain("remoteapplicationmode");
    }

    [Fact]
    public async Task Default_mode_is_desktop_and_domain_suffix_changes_the_target()
    {
        string vm = await CreateVmAsync();
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "lab.example.com");

        string file = await RdpAsync(vm, "");

        file.Should()
            .Contain($"full address:s:{vm}.lab.example.com")
            .And.Contain("username:s:VM\\" + AgentFixture.AdminUser);
    }

    [Fact]
    public async Task Shell_mode_uses_the_profiles_program_as_alternate_shell()
    {
        string vm = await CreateVmAsync();
        ShellProfile profile = await NewProfileAsync();

        string file = await RdpAsync(vm, $"?mode=shell&profile={profile.Id}");

        file.Should().Contain("alternate shell:s:\"C:\\Program Files (x86)\\STEPS\\Steps.exe\" /x");
        file.Should()
            .Contain("shell working directory:s:C:\\STEPS")
            .And.NotContain("remoteapplicationmode");
    }

    [Fact]
    public async Task Remoteapp_mode_uses_remoteapp_settings()
    {
        string vm = await CreateVmAsync();
        ShellProfile profile = await NewProfileAsync(p =>
        {
            p.Mode = RdpMode.RemoteApp;
            p.Program = "||steps";
        });

        string file = await RdpAsync(vm, $"?mode=remoteapp&profile={profile.Id}");

        file.Should()
            .Contain("remoteapplicationmode:i:1")
            .And.Contain("remoteapplicationprogram:s:||steps")
            .And.Contain("remoteapplicationname:s:STEPS");
        file.Should().NotContain("alternate shell");
    }

    [Fact]
    public async Task The_profile_decides_the_mode_when_none_is_given()
    {
        string vm = await CreateVmAsync();
        ShellProfile profile = await NewProfileAsync(p => p.Mode = RdpMode.RemoteApp);

        string file = await RdpAsync(vm, $"?profile={profile.Id}");

        file.Should().Contain("remoteapplicationmode:i:1");
    }

    [Fact]
    public async Task Shell_and_remoteapp_need_a_profile()
    {
        string vm = await CreateVmAsync();
        HttpClient http = Http();

        (await http.GetAsync($"/api/vms/{vm}/rdp-file?mode=shell"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await http.GetAsync($"/api/vms/{vm}/rdp-file?mode=remoteapp"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await http.GetAsync($"/api/vms/{vm}/rdp-file?mode=banana"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await http.GetAsync($"/api/vms/{vm}/rdp-file?profile=missing"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Admins_may_pass_an_ad_hoc_program_but_users_may_not()
    {
        string user = NewUser(Permission.RdpConnect, Permission.VmViewOwn);
        string vm = await CreateVmAsync(user);

        string asAdmin = await RdpAsync(vm, "?mode=shell&program=notepad.exe&args=a.txt");
        HttpResponseMessage asUser = await Http(user)
            .GetAsync($"/api/vms/{vm}/rdp-file?mode=shell&program=notepad.exe");

        asAdmin.Should().Contain("alternate shell:s:notepad.exe a.txt");
        asUser.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Disallowed_profiles_are_hidden_and_refused()
    {
        string allowed = NewUser(Permission.RdpConnect, Permission.VmViewOwn);
        string denied = NewUser(Permission.RdpConnect, Permission.VmViewOwn);
        string vm = await CreateVmAsync(allowed);
        Resolve<VmSharingService>().ShareVm(vm, allowed, denied, [Permission.RdpConnect]);
        ShellProfile profile = await NewProfileAsync(p => p.AllowedUsers = [allowed]);

        List<ShellProfile> forAllowed = await ClientFor(allowed).Profiles.ListForVmAsync(vm);
        List<ShellProfile> forDenied = await ClientFor(denied).Profiles.ListForVmAsync(vm);
        HttpResponseMessage refused = await Http(denied)
            .GetAsync($"/api/vms/{vm}/rdp-file?profile={profile.Id}");

        forAllowed.Should().Contain(p => p.Id == profile.Id);
        forDenied.Should().NotContain(p => p.Id == profile.Id);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RdpAsync(vm, $"?profile={profile.Id}", allowed)).Should().Contain("alternate shell");
    }

    [Fact]
    public async Task Roles_and_permissions_gate_profiles()
    {
        string plain = NewUser(Permission.RdpConnect, Permission.VmViewOwn);
        string privileged = NewUser(Permission.RdpConnect, Permission.VmViewOwn, Permission.VmExec);
        ShellProfile adminOnly = await NewProfileAsync(p => p.AllowedRoles = ["admin"]);
        ShellProfile needsExec = await NewProfileAsync(p => p.AllowedRoles = [Permission.VmExec]);

        List<ShellProfile> plainList = await ClientFor(plain).Profiles.ListAsync();
        List<ShellProfile> privilegedList = await ClientFor(privileged).Profiles.ListAsync();
        List<ShellProfile> adminList = await Admin.Profiles.ListAsync();

        plainList.Should().NotContain(p => p.Id == adminOnly.Id || p.Id == needsExec.Id);
        privilegedList
            .Should()
            .Contain(p => p.Id == needsExec.Id)
            .And.NotContain(p => p.Id == adminOnly.Id);
        adminList
            .Should()
            .Contain(p => p.Id == adminOnly.Id)
            .And.Contain(p => p.Id == needsExec.Id);
        (await StatusOfAsync(() => ClientFor(plain).Profiles.GetAsync(adminOnly.Id)))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Required_labels_limit_profiles_to_matching_vms()
    {
        string template = await EnsureTemplateAsync();
        string matching = await CreateVmAsync();
        string other = await CreateVmAsync();
        await Admin.Vms.UpdateMetadataAsync(
            other,
            new UpdateVmMetadataRequest
            {
                Labels = new() { ["x"] = "y" },
                MergeLabels = true,
            }
        );
        ShellProfile profile = await NewProfileAsync(p =>
            p.RequiredLabels = new() { [VmLabels.Template] = template }
        );
        await Admin.Vms.UpdateMetadataAsync(
            other,
            new UpdateVmMetadataRequest { RemoveLabels = [VmLabels.Template] }
        );

        (await Admin.Profiles.ListForVmAsync(matching)).Should().Contain(p => p.Id == profile.Id);
        (await Admin.Profiles.ListForVmAsync(other)).Should().NotContain(p => p.Id == profile.Id);
        (await Http().GetAsync($"/api/vms/{other}/rdp-file?profile={profile.Id}"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Vms_can_restrict_the_offered_profiles_with_the_profiles_label()
    {
        string vm = await CreateVmAsync();
        ShellProfile first = await NewProfileAsync();
        ShellProfile second = await NewProfileAsync();
        await Admin.Vms.UpdateMetadataAsync(
            vm,
            new UpdateVmMetadataRequest
            {
                Labels = new() { [VmLabels.Profiles] = first.Id },
                MergeLabels = true,
            }
        );

        List<ShellProfile> offered = await Admin.Profiles.ListForVmAsync(vm);

        offered.Should().Contain(p => p.Id == first.Id).And.NotContain(p => p.Id == second.Id);
    }

    [Fact]
    public async Task Disabled_profiles_are_not_offered()
    {
        string vm = await CreateVmAsync();
        ShellProfile profile = await NewProfileAsync(p => p.Enabled = false);

        (await Admin.Profiles.ListForVmAsync(vm)).Should().NotContain(p => p.Id == profile.Id);
        (await Http().GetAsync($"/api/vms/{vm}/rdp-file?profile={profile.Id}"))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Profile_management_needs_the_permission()
    {
        string user = NewUser(Permission.RdpConnect, Permission.VmViewOwn);
        VmManagerClient client = ClientFor(user);
        ShellProfile profile = await NewProfileAsync();

        (
            await StatusOfAsync(() =>
                client.Profiles.CreateAsync(new ShellProfile { Name = "x", Program = "y" })
            )
        )
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => client.Profiles.UpdateAsync(profile)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => client.Profiles.DeleteAsync(profile.Id)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Profiles_can_be_updated_and_deleted()
    {
        ShellProfile profile = await NewProfileAsync();
        profile.Program = @"C:\new.exe";

        ShellProfile updated = await Admin.Profiles.UpdateAsync(profile);
        await Admin.Profiles.DeleteAsync(profile.Id);

        updated.Program.Should().Be(@"C:\new.exe");
        (await StatusOfAsync(() => Admin.Profiles.GetAsync(profile.Id)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => Admin.Profiles.UpdateAsync(profile)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => Admin.Profiles.DeleteAsync(profile.Id)))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Invalid_profiles_are_rejected_and_duplicates_conflict()
    {
        ShellProfile profile = await NewProfileAsync();

        (
            await StatusOfAsync(() =>
                Admin.Profiles.CreateAsync(new ShellProfile { Name = "x", Mode = RdpMode.Shell })
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Profiles.CreateAsync(
                    new ShellProfile
                    {
                        Name = "x",
                        Mode = RdpMode.Shell,
                        Program = "a\r\nb",
                    }
                )
            )
        ).Should().Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Profiles.CreateAsync(
                    new ShellProfile
                    {
                        Id = profile.Id,
                        Name = "dup",
                        Program = "x",
                    }
                )
            )
        ).Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_client_downloads_rdp_files()
    {
        string vm = await CreateVmAsync();
        ShellProfile profile = await NewProfileAsync();

        string file = await Admin.Profiles.GetRdpFileAsync(vm, "shell", profile.Id);

        file.Should().Contain("alternate shell:s:");
    }

    [Fact]
    public async Task Rdp_files_require_rdp_access_to_the_vm()
    {
        string vm = await CreateVmAsync();
        string user = NewUser(Permission.RdpConnect, Permission.VmViewOwn);

        (await Http(user).GetAsync($"/api/vms/{vm}/rdp-file"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        (await Http(user).GetAsync($"/api/vms/{vm}/rdp-profiles"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
    }
}

public sealed class ApiSurfaceTests : IntegrationTestBase
{
    public ApiSurfaceTests(AgentFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task OpenApi_document_lists_the_new_endpoints_with_documentation()
    {
        HttpClient http = Http();

        HttpResponseMessage response = await http.GetAsync("/swagger/v1/swagger.json");
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement paths = doc.RootElement.GetProperty("paths");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        string[] expected =
        [
            "/api/tokens",
            "/api/tokens/{id}",
            "/api/vms/{name}",
            "/api/vms/{name}/exec",
            "/api/vms/{name}/exec/{id}",
            "/api/vms/{name}/exec/{id}/stream",
            "/api/vms/{name}/files",
            "/api/vms/{name}/files/stat",
            "/api/vms/{name}/ready",
            "/api/vms/{name}/metadata",
            "/api/vms/{name}/endpoints",
            "/api/vms/{name}/network",
            "/api/vms/{name}/tunnel",
            "/api/vms/{name}/rdp-file",
            "/api/vms/{name}/rdp-profiles",
            "/api/templates",
            "/api/templates/{reference}/vms",
            "/api/pools",
            "/api/pools/{id}/claim",
            "/api/pools/{id}/metrics",
            "/api/profiles",
            "/api/events",
            "/api/webhooks",
            "/api/tasks/{id}",
            "/api/environments/{key}/wait",
            "/api/environments/{key}/reset",
            "/api/environments/{key}/resume",
        ];
        foreach (string path in expected)
            paths.TryGetProperty(path, out _).Should().BeTrue(because: path);

        paths
            .GetProperty("/api/pools/{id}/claim")
            .GetProperty("post")
            .GetProperty("summary")
            .GetString()
            .Should()
            .Contain("ready VM");
    }

    [Fact]
    public async Task Anonymous_requests_are_rejected_on_the_new_endpoints()
    {
        HttpClient anonymous = Fx.Factory.CreateClient();

        foreach (
            string url in new[]
            {
                "/api/tokens",
                "/api/templates",
                "/api/pools",
                "/api/events/recent",
                "/api/profiles",
                "/api/vms/Dev-Win11/ready",
            }
        )
        {
            HttpResponseMessage response = await anonymous.GetAsync(url);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, because: url);
        }
    }

    [Fact]
    public async Task Errors_are_reported_as_json_with_an_error_message()
    {
        HttpClient http = Http();
        HttpResponseMessage response = await SendJsonAsync(
            http,
            HttpMethod.Post,
            "/api/tokens",
            new CreateApiTokenRequest { Name = "" }
        );

        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.GetProperty("error").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Client_maps_error_responses_to_exceptions()
    {
        Func<Task> act = () => Admin.Environments.GetAsync("does-not-exist");

        VmManagerApiException ex = (await act.Should().ThrowAsync<VmManagerApiException>()).Which;
        ex.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Client_reports_the_server_error_message()
    {
        Func<Task> act = () =>
            Admin.Tokens.CreateAsync(new CreateApiTokenRequest { Name = "x", Scopes = ["nope"] });

        (await act.Should().ThrowAsync<VmManagerApiException>())
            .Which.Message.Should()
            .Contain("Unknown scope");
    }

    [Fact]
    public async Task Client_waits_for_background_tasks_and_surfaces_failures()
    {
        TaskAccepted ok = await Admin.Templates.CreateAsync(
            new CreateTemplateRequest { SourceVm = "Dev-Win11", Name = Fx.UniqueName("t") }
        );
        BackgroundTaskInfo finished = await Admin.Tasks.WaitAsync(
            ok.TaskId,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(50)
        );
        Func<Task> missing = () => Admin.Tasks.WaitAsync("nope", TimeSpan.FromSeconds(1));

        finished.IsComplete.Should().BeTrue();
        (await missing.Should().ThrowAsync<VmManagerApiException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Client_can_snapshot_clone_and_manage_vms()
    {
        string vm = await CreateVmAsync();

        await Admin.Snapshots.CreateAsync(vm, "checkpoint");
        List<VmSnapshot> snapshots = await Admin.Snapshots.ListAsync(vm);
        await Admin.Snapshots.RestoreAsync(vm, "checkpoint");
        await Admin.Vms.SetNotesAsync(vm, "hello");
        await Admin.Snapshots.DeleteAsync(vm, "checkpoint");

        snapshots.Should().Contain(s => s.Name == "checkpoint");
        (await Admin.Snapshots.ListAsync(vm)).Should().NotContain(s => s.Name == "checkpoint");
        (await Admin.Vms.GetAsync(vm)).Notes.Should().Be("hello");
    }

    [Fact]
    public async Task Client_can_start_stop_reset_and_delete()
    {
        string vm = await CreateVmAsync();

        await Admin.Vms.StopAsync(vm);
        (await Admin.Vms.GetAsync(vm)).State.Should().Be("Off");
        await Admin.Vms.StartAsync(vm);
        (await Admin.Vms.GetAsync(vm)).State.Should().Be("Running");
        await Admin.Vms.ResetAsync(vm);
        await Admin.Vms.DeleteAsync(vm);

        (await StatusOfAsync(() => Admin.Vms.GetAsync(vm))).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Client_can_be_created_from_options_with_a_token()
    {
        string token = await CreateTokenAsync(null);

        using VmManagerClient client = new VmManagerClient(
            Fx.Factory.CreateClient(),
            new VmManagerClientOptions { Token = token }
        );

        (await client.Auth.GetCurrentUserAsync()).AuthType.Should().Be("Bearer");
    }

    [Fact]
    public void Client_requires_a_base_address()
    {
        Action act = () => new VmManagerClient(new VmManagerClientOptions());

        act.Should().Throw<ArgumentException>();
    }
}
