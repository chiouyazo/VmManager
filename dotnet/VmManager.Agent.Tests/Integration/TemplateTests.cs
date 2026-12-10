using System.Net;
using FluentAssertions;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class TemplateTests : IntegrationTestBase
{
    public TemplateTests(AgentFixture fixture)
        : base(fixture) { }

    private async Task<string> NewTemplateAsync(string? source = null)
    {
        string name = Fx.UniqueName("tpl");
        TaskAccepted accepted = await Admin.Templates.CreateAsync(
            new CreateTemplateRequest
            {
                SourceVm = source ?? "Dev-Win11",
                Name = name,
                Description = "d",
            }
        );
        await Admin.Tasks.WaitAsync(
            accepted.TaskId,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100)
        );
        return name;
    }

    [Fact]
    public async Task Template_can_be_created_from_a_vm_and_listed()
    {
        string name = await NewTemplateAsync();

        VmTemplate template = await Admin.Templates.GetAsync(name);
        List<VmTemplate> all = await Admin.Templates.ListAsync();

        template.SourceVmName.Should().Be("Dev-Win11");
        template.CreatedBy.Should().Be(AgentFixture.AdminUser);
        template.TemplateVmId.Should().BeGreaterThan(0);
        all.Should().Contain(t => t.Name == name);
    }

    [Fact]
    public async Task Templates_can_be_found_by_vmid()
    {
        string name = await NewTemplateAsync();
        VmTemplate template = await Admin.Templates.GetAsync(name);

        VmTemplate byId = await Admin.Templates.GetAsync(template.TemplateVmId.ToString());

        byId.Name.Should().Be(name);
    }

    [Fact]
    public async Task Duplicate_template_names_conflict()
    {
        string name = await NewTemplateAsync();

        HttpStatusCode status = await StatusOfAsync(() =>
            Admin.Templates.CreateAsync(
                new CreateTemplateRequest { SourceVm = "Dev-Win11", Name = name.ToUpperInvariant() }
            )
        );

        status.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Template_creation_validates_its_input()
    {
        (
            await StatusOfAsync(() =>
                Admin.Templates.CreateAsync(
                    new CreateTemplateRequest { SourceVm = "Dev-Win11", Name = " " }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Templates.CreateAsync(
                    new CreateTemplateRequest { SourceVm = "", Name = "x1" }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Vm_from_template_gets_owner_labels_ttl_snapshot_and_template_label()
    {
        string template = await NewTemplateAsync();
        string name = Fx.UniqueName("vm");

        TaskAccepted accepted = await Admin.Templates.CreateVmAsync(
            template,
            new CreateVmFromTemplateRequest
            {
                Name = name,
                MemoryMb = 3072,
                CpuCount = 3,
                Labels = new() { ["pr"] = "9" },
                TtlMinutes = 120,
                FullClone = true,
                Networks = [new VmNetworkSpec { Bridge = "vmbr9", VlanTag = 5 }],
                Start = true,
            }
        );
        await Admin.Tasks.WaitAsync(
            accepted.TaskId,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100)
        );

        VmInstance vm = await Admin.Vms.GetAsync(name);
        vm.Owner.Should().Be(AgentFixture.AdminUser);
        vm.State.Should().Be("Running");
        vm.Labels.Should().Contain("pr", "9").And.Contain(VmLabels.Template, template);
        vm.ExpiresAt!.Value.Should()
            .BeCloseTo(DateTime.UtcNow.AddMinutes(120), TimeSpan.FromMinutes(1));
        (await Admin.Snapshots.ListAsync(name)).Should().Contain(s => s.Name == "Base");
    }

    [Fact]
    public async Task Creating_a_vm_validates_name_template_and_labels()
    {
        string template = await NewTemplateAsync();

        (
            await StatusOfAsync(() =>
                Admin.Templates.CreateVmAsync(
                    template,
                    new CreateVmFromTemplateRequest { Name = "bad name!" }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Templates.CreateVmAsync(
                    "missing",
                    new CreateVmFromTemplateRequest { Name = "ok-name" }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.NotFound);
        (
            await StatusOfAsync(() =>
                Admin.Templates.CreateVmAsync(
                    template,
                    new CreateVmFromTemplateRequest { Name = "Dev-Win11" }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.Conflict);
        (
            await StatusOfAsync(() =>
                Admin.Templates.CreateVmAsync(
                    template,
                    new CreateVmFromTemplateRequest { Name = Fx.UniqueName("v"), TtlMinutes = 0 }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Users_cannot_set_another_owner_or_system_labels()
    {
        string template = await NewTemplateAsync();
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);
        string other = NewUser(Permission.VmViewOwn);
        VmManagerClient client = ClientFor(user);

        (
            await StatusOfAsync(() =>
                client.Templates.CreateVmAsync(
                    template,
                    new CreateVmFromTemplateRequest { Name = Fx.UniqueName("v"), Owner = other }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (
            await StatusOfAsync(() =>
                client.Templates.CreateVmAsync(
                    template,
                    new CreateVmFromTemplateRequest
                    {
                        Name = Fx.UniqueName("v"),
                        Labels = new() { [VmLabels.Pool] = "x" },
                    }
                )
            )
        ).Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Users_with_create_permission_can_create_vms_for_themselves()
    {
        string template = await NewTemplateAsync();
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);
        VmManagerClient client = ClientFor(user);
        string name = Fx.UniqueName("v");

        TaskAccepted accepted = await client.Templates.CreateVmAsync(
            template,
            new CreateVmFromTemplateRequest { Name = name }
        );
        await client.Tasks.WaitAsync(
            accepted.TaskId,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100)
        );

        (await client.Vms.GetAsync(name)).Owner.Should().Be(user);
    }

    [Fact]
    public async Task Quota_is_enforced()
    {
        string template = await NewTemplateAsync();
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);
        Resolve<UserService>().UpdateMaxVms(user, 1);
        VmManagerClient client = ClientFor(user);
        TaskAccepted first = await client.Templates.CreateVmAsync(
            template,
            new CreateVmFromTemplateRequest { Name = Fx.UniqueName("v") }
        );
        await client.Tasks.WaitAsync(
            first.TaskId,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100)
        );

        HttpStatusCode status = await StatusOfAsync(() =>
            client.Templates.CreateVmAsync(
                template,
                new CreateVmFromTemplateRequest { Name = Fx.UniqueName("v") }
            )
        );

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Template_management_requires_the_template_permission()
    {
        string template = await NewTemplateAsync();
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);
        VmManagerClient client = ClientFor(user);

        (
            await StatusOfAsync(() =>
                client.Templates.CreateAsync(
                    new CreateTemplateRequest { SourceVm = "Dev-Win11", Name = "nope" }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => client.Templates.DeleteAsync(template)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await client.Templates.ListAsync()).Should().Contain(t => t.Name == template);
    }

    [Fact]
    public async Task Only_vm_owners_can_turn_a_vm_into_a_template()
    {
        string owner = NewUser(Permission.TemplateManage, Permission.VmViewOwn);
        string stranger = NewUser(Permission.TemplateManage, Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner);

        (
            await StatusOfAsync(() =>
                ClientFor(stranger)
                    .Templates.CreateAsync(
                        new CreateTemplateRequest { SourceVm = vm, Name = Fx.UniqueName("t") }
                    )
            )
        )
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (
            await StatusOfAsync(() =>
                ClientFor(owner)
                    .Templates.CreateAsync(
                        new CreateTemplateRequest { SourceVm = vm, Name = Fx.UniqueName("t") }
                    )
            )
        )
            .Should()
            .Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Templates_without_view_permission_are_hidden()
    {
        string user = NewUser(Permission.VmViewOwn);

        (await StatusOfAsync(() => ClientFor(user).Templates.ListAsync()))
            .Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Deleting_a_template_removes_it()
    {
        string name = await NewTemplateAsync();

        await Admin.Templates.DeleteAsync(name);

        (await StatusOfAsync(() => Admin.Templates.GetAsync(name)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => Admin.Templates.DeleteAsync(name)))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Task_status_is_only_visible_to_the_task_owner()
    {
        string template = await NewTemplateAsync();
        string user = NewUser(Permission.VmCreate, Permission.VmViewOwn);
        string other = NewUser(Permission.VmCreate, Permission.VmViewOwn);
        TaskAccepted accepted = await ClientFor(user)
            .Templates.CreateVmAsync(
                template,
                new CreateVmFromTemplateRequest { Name = Fx.UniqueName("v") }
            );

        (await ClientFor(user).Tasks.GetAsync(accepted.TaskId))
            .Title.Should()
            .Contain("Creating VM");
        (await StatusOfAsync(() => ClientFor(other).Tasks.GetAsync(accepted.TaskId)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await Admin.Tasks.GetAsync(accepted.TaskId)).Id.Should().Be(accepted.TaskId);
    }
}
