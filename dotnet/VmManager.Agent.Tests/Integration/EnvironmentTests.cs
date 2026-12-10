using System.Net;
using FluentAssertions;
using VmManager.Agent.Features.Environments;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class EnvironmentAccessTests : IntegrationTestBase
{
    public EnvironmentAccessTests(AgentFixture fixture)
        : base(fixture) { }

    private static readonly string[] EnvPermissions =
    [
        Permission.TestEnvManage,
        Permission.VmViewOwn,
    ];

    [Fact]
    public void Default_user_permissions_do_not_include_environment_management()
    {
        Permission.DefaultUser.Should().NotContain(Permission.TestEnvManage);
        Permission.All.Should().Contain(Permission.TestEnvManage);
    }

    [Fact]
    public async Task Users_without_the_permission_are_denied()
    {
        string user = NewUser(Permission.VmViewOwn);

        HttpStatusCode status = await StatusOfAsync(() => ClientFor(user).Environments.ListAsync());

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Owner_sees_own_environment_and_others_do_not()
    {
        string alice = NewUser(EnvPermissions);
        string bob = NewUser(EnvPermissions);
        VmManagerClient asAlice = ClientFor(alice);
        VmManagerClient asBob = ClientFor(bob);
        EnvironmentView env = await ProvisionAsync(asAlice);

        (await asAlice.Environments.ListAsync()).Should().Contain(e => e.Key == env.Key);
        (await asBob.Environments.ListAsync()).Should().NotContain(e => e.Key == env.Key);
        (await StatusOfAsync(() => asBob.Environments.GetAsync(env.Key)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => asBob.Environments.GetLogAsync(env.Key)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => asBob.Environments.DeleteAsync(env.Key)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => asBob.Environments.ExtendAsync(env.Key, 10)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => asBob.Environments.ResetAsync(env.Key)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await asAlice.Environments.GetAsync(env.Key)).Owner.Should().Be(alice);
    }

    [Fact]
    public async Task Admin_sees_all_environments()
    {
        string alice = NewUser(EnvPermissions);
        EnvironmentView env = await ProvisionAsync(ClientFor(alice));

        (await Admin.Environments.ListAsync()).Should().Contain(e => e.Key == env.Key);
        (await Admin.Environments.GetAsync(env.Key)).Owner.Should().Be(alice);
    }

    [Fact]
    public async Task Shared_user_can_view_but_not_change()
    {
        string alice = NewUser(EnvPermissions);
        string bob = NewUser(EnvPermissions);
        EnvironmentView env = await ProvisionAsync(ClientFor(alice));
        Resolve<VmSharingService>().ShareVm(env.VmName, alice, bob, [Permission.RdpConnect]);
        VmManagerClient asBob = ClientFor(bob);

        (await asBob.Environments.GetAsync(env.Key)).Key.Should().Be(env.Key);
        (await asBob.Environments.ListAsync()).Should().Contain(e => e.Key == env.Key);
        (await StatusOfAsync(() => asBob.Environments.DeleteAsync(env.Key)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => asBob.Environments.ExtendAsync(env.Key, 10)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => asBob.Environments.ResetAsync(env.Key)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Owner_can_extend_and_delete()
    {
        string alice = NewUser(EnvPermissions);
        VmManagerClient asAlice = ClientFor(alice);
        EnvironmentView env = await ProvisionAsync(asAlice);

        EnvironmentExtended extended = await asAlice.Environments.ExtendAsync(env.Key, 30);
        await asAlice.Environments.DeleteAsync(env.Key);

        extended.ExpiresAt.Should().BeAfter(env.ExpiresAt!.Value.AddMinutes(1));
        (await asAlice.Environments.ListAsync()).Should().NotContain(e => e.Key == env.Key);
    }

    [Fact]
    public async Task Others_cannot_replace_or_reuse_an_existing_environment()
    {
        string alice = NewUser(EnvPermissions);
        string bob = NewUser(EnvPermissions);
        EnvironmentView env = await ProvisionAsync(ClientFor(alice));

        HttpStatusCode replace = await StatusOfAsync(() =>
            ClientFor(bob)
                .Environments.ProvisionAsync(new EnvironmentProvisionRequest { Key = env.Key })
        );
        HttpStatusCode reuse = await StatusOfAsync(() =>
            ClientFor(bob)
                .Environments.ProvisionAsync(
                    new EnvironmentProvisionRequest
                    {
                        Key = env.Key,
                        IfExists = EnvironmentExistsBehavior.Reuse,
                    }
                )
        );

        replace.Should().Be(HttpStatusCode.Forbidden);
        reuse.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Setting_another_owner_requires_admin_or_a_service_token_that_may_set_owner()
    {
        string alice = NewUser(EnvPermissions);
        string bob = NewUser(EnvPermissions);

        HttpStatusCode byUser = await StatusOfAsync(() =>
            ClientFor(alice)
                .Environments.ProvisionAsync(
                    new EnvironmentProvisionRequest { Key = Fx.UniqueName("env"), Owner = bob }
                )
        );
        EnvironmentView byAdmin = await ProvisionAsync(Admin, configure: r => r.Owner = bob);

        byUser.Should().Be(HttpStatusCode.Forbidden);
        byAdmin.Owner.Should().Be(bob);
        byAdmin.CreatedBy.Should().Be(AgentFixture.AdminUser);
        (await ClientFor(bob).Environments.GetAsync(byAdmin.Key)).Key.Should().Be(byAdmin.Key);
    }

    [Fact]
    public async Task Service_token_with_set_owner_provisions_for_users_and_keeps_control()
    {
        string alice = NewUser(EnvPermissions);
        string token = await CreateTokenAsync(
            null,
            [Permission.TestEnvManage, Permission.VmViewOwn],
            ApiTokenKind.Service,
            canSetOwner: true
        );
        VmManagerClient service = ClientWithToken(token);

        EnvironmentView env = await ProvisionAsync(service, configure: r => r.Owner = alice);
        await service.Environments.ExtendAsync(env.Key, 5);
        await service.Environments.DeleteAsync(env.Key);

        env.Owner.Should().Be(alice);
        env.CreatedBy.Should().StartWith("svc:");
    }

    [Fact]
    public async Task Service_token_without_set_owner_cannot_choose_the_owner()
    {
        string alice = NewUser(EnvPermissions);
        string token = await CreateTokenAsync(
            null,
            [Permission.TestEnvManage],
            ApiTokenKind.Service,
            canSetOwner: false
        );

        HttpStatusCode status = await StatusOfAsync(() =>
            ClientWithToken(token)
                .Environments.ProvisionAsync(
                    new EnvironmentProvisionRequest { Key = Fx.UniqueName("env"), Owner = alice }
                )
        );

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task System_labels_from_non_admins_are_dropped()
    {
        string alice = NewUser(EnvPermissions);

        EnvironmentView env = await ProvisionAsync(
            ClientFor(alice),
            configure: r =>
            {
                r.Labels["pr"] = "42";
                r.Labels[VmLabels.Pool] = "sneaky";
            }
        );

        env.Labels.Should().ContainKey("pr").And.NotContainKey(VmLabels.Pool);
    }

    [Fact]
    public async Task Environment_vm_carries_labels_and_the_environment_key()
    {
        EnvironmentView env = await ProvisionAsync(Admin, configure: r => r.Labels["pr"] = "7");

        VmInstance vm = await Admin.Vms.GetAsync(env.VmName);

        vm.Labels.Should().Contain("pr", "7").And.Contain(VmLabels.Environment, env.Key);
        (
            await Admin.Vms.ListAsync(
                new VmListFilter { Labels = { $"{VmLabels.Environment}={env.Key}" } }
            )
        )
            .Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be(env.VmName);
    }

    [Fact]
    public async Task Provisioning_with_an_unknown_image_is_a_bad_request()
    {
        HttpStatusCode status = await StatusOfAsync(() =>
            Admin.Environments.ProvisionAsync(
                new EnvironmentProvisionRequest
                {
                    Key = Fx.UniqueName("env"),
                    Image = "does-not-exist",
                }
            )
        );

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Provisioning_requires_a_key()
    {
        HttpStatusCode status = await StatusOfAsync(() =>
            Admin.Environments.ProvisionAsync(new EnvironmentProvisionRequest { Key = " " })
        );

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Reuse_returns_the_existing_environment()
    {
        EnvironmentView env = await ProvisionAsync(Admin);

        EnvironmentProvisionAccepted again = await Admin.Environments.ProvisionAsync(
            new EnvironmentProvisionRequest
            {
                Key = env.Key,
                IfExists = EnvironmentExistsBehavior.Reuse,
            }
        );

        again.Reused.Should().BeTrue();
    }

    [Fact]
    public async Task Fail_returns_conflict_when_the_environment_exists()
    {
        EnvironmentView env = await ProvisionAsync(Admin);

        HttpStatusCode status = await StatusOfAsync(() =>
            Admin.Environments.ProvisionAsync(
                new EnvironmentProvisionRequest
                {
                    Key = env.Key,
                    IfExists = EnvironmentExistsBehavior.Fail,
                }
            )
        );

        status.Should().Be(HttpStatusCode.Conflict);
    }
}

public sealed class EnvironmentFeatureTests : IntegrationTestBase
{
    public EnvironmentFeatureTests(AgentFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Wait_returns_404_for_unknown_environments()
    {
        HttpStatusCode status = await StatusOfAsync(() =>
            Admin.Environments.WaitAsync("never-existed", TimeSpan.FromSeconds(2))
        );

        status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Wait_endpoint_answers_202_while_provisioning_and_200_when_ready()
    {
        string key = Fx.UniqueName("env");
        EnvironmentStore store = Resolve<EnvironmentStore>();
        store.Upsert(
            new EnvironmentMetadata
            {
                Key = key,
                VmName = key,
                Owner = "admin",
                CreatedAt = DateTime.UtcNow,
                Status = EnvironmentStatus.Provisioning,
            }
        );
        HttpClient http = Http();

        HttpResponseMessage pending = await http.GetAsync(
            $"/api/environments/{key}/wait?timeoutSeconds=1"
        );
        EnvironmentMetadata env = store.Get(key)!;
        env.Status = EnvironmentStatus.Ready;
        store.Upsert(env);
        HttpResponseMessage ready = await http.GetAsync(
            $"/api/environments/{key}/wait?timeoutSeconds=1"
        );

        pending.StatusCode.Should().Be(HttpStatusCode.Accepted);
        ready.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Wait_unblocks_as_soon_as_the_environment_becomes_ready()
    {
        string key = Fx.UniqueName("env");
        EnvironmentStore store = Resolve<EnvironmentStore>();
        store.Upsert(
            new EnvironmentMetadata
            {
                Key = key,
                VmName = key,
                Owner = "admin",
                CreatedAt = DateTime.UtcNow,
                Status = EnvironmentStatus.Provisioning,
            }
        );

        Task<EnvironmentView> waiter = Admin.Environments.WaitAsync(key, TimeSpan.FromSeconds(20));
        await Task.Delay(300);
        EnvironmentMetadata env = store.Get(key)!;
        env.Status = EnvironmentStatus.Ready;
        store.Upsert(env);
        Resolve<VmManager.Agent.Features.Events.VmEventPublisher>().EnvironmentStatus(env);

        (await waiter).Status.Should().Be(EnvironmentStatus.Ready);
    }

    [Fact]
    public void GetLogText_failed_environment_without_log_file_returns_last_error()
    {
        string key = Fx.UniqueName("env");
        Resolve<EnvironmentStore>()
            .Upsert(
                new EnvironmentMetadata
                {
                    Key = key,
                    VmName = key,
                    Owner = "admin",
                    CreatedAt = DateTime.UtcNow,
                    Status = EnvironmentStatus.Failed,
                    LastError = "guest never became reachable",
                }
            );

        Resolve<EnvironmentService>().GetLogText(key).Should().Be("guest never became reachable");
    }

    [Fact]
    public void GetLogText_ready_environment_without_log_file_returns_null()
    {
        string key = Fx.UniqueName("env");
        Resolve<EnvironmentStore>()
            .Upsert(
                new EnvironmentMetadata
                {
                    Key = key,
                    VmName = key,
                    Owner = "admin",
                    CreatedAt = DateTime.UtcNow,
                    Status = EnvironmentStatus.Ready,
                }
            );

        Resolve<EnvironmentService>().GetLogText(key).Should().BeNull();
    }

    [Fact]
    public async Task Wait_reports_failed_environments_as_errors()
    {
        string key = Fx.UniqueName("env");
        Resolve<EnvironmentStore>()
            .Upsert(
                new EnvironmentMetadata
                {
                    Key = key,
                    VmName = key,
                    Owner = "admin",
                    CreatedAt = DateTime.UtcNow,
                    Status = EnvironmentStatus.Failed,
                    LastError = "boom",
                }
            );

        Func<Task> act = () => Admin.Environments.WaitAsync(key, TimeSpan.FromSeconds(5));

        (await act.Should().ThrowAsync<VmManagerApiException>())
            .Which.Message.Should()
            .Contain("boom");
    }

    [Fact]
    public async Task Reset_restores_the_ready_snapshot_and_returns_to_ready()
    {
        EnvironmentView env = await ProvisionAsync(Admin);
        DateTime? readyBefore = env.ReadyAt;

        EnvironmentProvisionAccepted accepted = await Admin.Environments.ResetAsync(env.Key);
        await Admin.Tasks.WaitAsync(
            accepted.TaskId!,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100)
        );
        EnvironmentView after = await Admin.Environments.WaitAsync(
            env.Key,
            TimeSpan.FromSeconds(20)
        );

        after.Status.Should().Be(EnvironmentStatus.Ready);
        after.ReadyAt.Should().BeOnOrAfter(readyBefore!.Value);
    }

    [Fact]
    public async Task Reset_without_a_ready_snapshot_is_a_conflict()
    {
        EnvironmentView env = await ProvisionAsync(Admin);
        await Admin.Snapshots.DeleteAsync(env.VmName, EnvironmentService.ReadySnapshotName);

        HttpStatusCode status = await StatusOfAsync(() => Admin.Environments.ResetAsync(env.Key));

        status.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Reset_publishes_environment_status_events()
    {
        EnvironmentView env = await ProvisionAsync(Admin);
        long since = Resolve<VmManager.Agent.Features.Events.EventBus>().LastId;

        EnvironmentProvisionAccepted accepted = await Admin.Environments.ResetAsync(env.Key);
        await Admin.Tasks.WaitAsync(
            accepted.TaskId!,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100)
        );

        List<VmEvent> events = await Admin.Events.GetRecentAsync(
            since,
            new EventFilter { EnvironmentKey = env.Key }
        );
        events.Select(e => e.State).Should().ContainInOrder("Resetting", "Ready");
    }

    [Fact]
    public async Task Interrupted_environments_are_marked_failed_by_default()
    {
        string key = Fx.UniqueName("env");
        Resolve<EnvironmentStore>()
            .Upsert(
                new EnvironmentMetadata
                {
                    Key = key,
                    VmName = key,
                    Owner = "admin",
                    CreatedAt = DateTime.UtcNow,
                    Status = EnvironmentStatus.Provisioning,
                }
            );

        int handled = await Resolve<EnvironmentService>().RecoverInterruptedAsync();

        handled.Should().BeGreaterThan(0);
        EnvironmentView view = await Admin.Environments.GetAsync(key);
        view.Status.Should().Be(EnvironmentStatus.Failed);
        view.LastError.Should().Contain("interrupted");
    }

    [Fact]
    public async Task Interrupted_environments_can_be_cleaned_up()
    {
        string key = Fx.UniqueName("env");
        Resolve<EnvironmentStore>()
            .Upsert(
                new EnvironmentMetadata
                {
                    Key = key,
                    VmName = key,
                    Owner = "admin",
                    CreatedAt = DateTime.UtcNow,
                    Status = EnvironmentStatus.Provisioning,
                }
            );
        using SettingsServiceScope _ = ChangeSettings(s => s.EnvRecoveryMode = "Cleanup");

        await Resolve<EnvironmentService>().RecoverInterruptedAsync();

        (await Admin.Environments.ListAsync()).Should().NotContain(e => e.Key == key);
    }

    [Fact]
    public async Task Interrupted_environments_can_be_resumed_from_the_stored_request()
    {
        string key = Fx.UniqueName("env");
        Resolve<EnvironmentStore>()
            .Upsert(
                new EnvironmentMetadata
                {
                    Key = key,
                    VmName = key,
                    Owner = "admin",
                    CreatedBy = "admin",
                    CreatedAt = DateTime.UtcNow,
                    Status = EnvironmentStatus.Provisioning,
                }
            );
        Resolve<EnvironmentRequestStore>()
            .Save(
                key,
                new EnvironmentProvisionRequest
                {
                    Key = key,
                    MemoryMb = 1024,
                    CpuCount = 1,
                }
            );
        using SettingsServiceScope _ = ChangeSettings(s => s.EnvRecoveryMode = "Resume");

        await Resolve<EnvironmentService>().RecoverInterruptedAsync();

        EnvironmentView view = await Admin.Environments.WaitAsync(key, TimeSpan.FromSeconds(60));
        view.Status.Should().Be(EnvironmentStatus.Ready);
    }

    [Fact]
    public async Task Resume_without_a_stored_request_is_a_conflict()
    {
        string key = Fx.UniqueName("env");
        Resolve<EnvironmentStore>()
            .Upsert(
                new EnvironmentMetadata
                {
                    Key = key,
                    VmName = key,
                    Owner = "admin",
                    CreatedAt = DateTime.UtcNow,
                    Status = EnvironmentStatus.Failed,
                }
            );

        HttpStatusCode status = await StatusOfAsync(() => Admin.Environments.ResumeAsync(key));

        status.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Failed_environments_can_be_resumed_manually()
    {
        string key = Fx.UniqueName("env");
        Resolve<EnvironmentStore>()
            .Upsert(
                new EnvironmentMetadata
                {
                    Key = key,
                    VmName = key,
                    Owner = "admin",
                    CreatedBy = "admin",
                    CreatedAt = DateTime.UtcNow,
                    Status = EnvironmentStatus.Failed,
                }
            );
        Resolve<EnvironmentRequestStore>().Save(key, new EnvironmentProvisionRequest { Key = key });

        await Admin.Environments.ResumeAsync(key);

        (await Admin.Environments.WaitAsync(key, TimeSpan.FromSeconds(60)))
            .Status.Should()
            .Be(EnvironmentStatus.Ready);
    }

    [PowerShellFact]
    public async Task Binary_attachments_are_written_into_the_guest()
    {
        byte[] content = new byte[150_000];
        new Random(7).NextBytes(content);
        string target = Path.Combine(
            Path.GetTempPath(),
            "vmm-attach-" + Guid.NewGuid().ToString("N"),
            "payload.bin"
        );

        try
        {
            await ProvisionAsync(
                Admin,
                configure: r => r.Provision.BinaryFiles[target] = Convert.ToBase64String(content)
            );

            File.ReadAllBytes(target).Should().Equal(content);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(target);
            if (dir != null && Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Environments_can_be_created_from_a_template()
    {
        string template = await EnsureTemplateAsync();

        EnvironmentView env = await ProvisionAsync(
            Admin,
            configure: r =>
            {
                r.Template = template;
                r.ShellProfiles = ["steps"];
            }
        );

        env.Template.Should().Be(template);
        env.ShellProfiles.Should().Equal("steps");
        VmInstance vm = await Admin.Vms.GetAsync(env.VmName);
        vm.Labels.Should().Contain(VmLabels.Template, template);
        vm.Labels.Should().Contain(VmLabels.Profiles, "steps");
        vm.Owner.Should().Be(AgentFixture.AdminUser);
    }

    [Fact]
    public async Task Unknown_template_is_a_bad_request()
    {
        HttpStatusCode status = await StatusOfAsync(() =>
            Admin.Environments.ProvisionAsync(
                new EnvironmentProvisionRequest { Key = Fx.UniqueName("env"), Template = "missing" }
            )
        );

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Expired_environments_are_reaped_and_their_vm_removed()
    {
        EnvironmentView env = await ProvisionAsync(Admin);
        EnvironmentStore store = Resolve<EnvironmentStore>();
        EnvironmentMetadata meta = store.Get(env.Key)!;
        meta.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        store.Upsert(meta);

        await Resolve<EnvironmentService>().CleanupAsync(120);

        (await Admin.Environments.ListAsync()).Should().NotContain(e => e.Key == env.Key);
        (await Admin.Vms.ListAsync()).Should().NotContain(v => v.Name == env.VmName);
    }
}
