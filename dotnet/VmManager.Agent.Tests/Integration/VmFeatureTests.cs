using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VmManager.Agent.Features.Network;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class VmLabelTests : IntegrationTestBase
{
    public VmLabelTests(AgentFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Labels_can_be_set_and_found_with_the_label_filter()
    {
        string tag = Fx.UniqueName("tag");
        string vm = await CreateVmAsync();

        await Admin.Vms.UpdateMetadataAsync(
            vm,
            new UpdateVmMetadataRequest
            {
                Labels = new() { ["suite"] = tag, ["team"] = "qa" },
            }
        );

        List<VmInstance> hit = await Admin.Vms.ListAsync(
            new VmListFilter { Labels = { $"suite={tag}" } }
        );
        List<VmInstance> both = await Admin.Vms.ListAsync(
            new VmListFilter { Labels = { $"suite={tag}", "team=qa" } }
        );
        List<VmInstance> miss = await Admin.Vms.ListAsync(
            new VmListFilter { Labels = { $"suite={tag}", "team=dev" } }
        );
        List<VmInstance> keyOnly = await Admin.Vms.ListAsync(
            new VmListFilter { Labels = { "team" } }
        );

        hit.Should().ContainSingle().Which.Name.Should().Be(vm);
        both.Should().ContainSingle();
        miss.Should().BeEmpty();
        keyOnly.Should().Contain(v => v.Name == vm);
    }

    [Fact]
    public async Task Merge_and_remove_change_only_the_requested_labels()
    {
        string vm = await CreateVmAsync(labels: new() { ["a"] = "1", ["b"] = "2" });

        VmMetadata merged = await Admin.Vms.UpdateMetadataAsync(
            vm,
            new UpdateVmMetadataRequest
            {
                Labels = new() { ["c"] = "3" },
                MergeLabels = true,
                RemoveLabels = ["a"],
            }
        );
        VmMetadata replaced = await Admin.Vms.UpdateMetadataAsync(
            vm,
            new UpdateVmMetadataRequest { Labels = new() { ["only"] = "x" } }
        );

        merged.Labels.Should().Contain("b", "2").And.Contain("c", "3").And.NotContainKey("a");
        replaced.Labels.Should().Contain("only", "x").And.NotContainKey("b");
        replaced
            .Labels.Should()
            .ContainKey(VmLabels.Template, because: "system labels survive replacements");
    }

    [Fact]
    public async Task Labels_appear_on_the_vm_list_and_single_vm_endpoint()
    {
        string vm = await CreateVmAsync(labels: new() { ["k"] = "v" });

        VmInstance single = await Admin.Vms.GetAsync(vm);
        VmInstance listed = (await Admin.Vms.ListAsync()).Single(v => v.Name == vm);

        single.Labels.Should().Contain("k", "v");
        listed.Labels.Should().Contain("k", "v");
        single.Owner.Should().Be(AgentFixture.AdminUser);
    }

    [Fact]
    public async Task Invalid_labels_are_rejected()
    {
        string vm = await CreateVmAsync();

        (
            await StatusOfAsync(() =>
                Admin.Vms.UpdateMetadataAsync(
                    vm,
                    new UpdateVmMetadataRequest { Labels = new() { ["bad=key"] = "x" } }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Vms.UpdateMetadataAsync(
                    vm,
                    new UpdateVmMetadataRequest { Labels = new() { [""] = "x" } }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Vms.UpdateMetadataAsync(
                    vm,
                    new UpdateVmMetadataRequest { Labels = new() { ["k"] = new string('x', 300) } }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task System_label_keys_are_reserved_for_admins()
    {
        string owner = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner);

        HttpStatusCode byOwner = await StatusOfAsync(() =>
            ClientFor(owner)
                .Vms.UpdateMetadataAsync(
                    vm,
                    new UpdateVmMetadataRequest
                    {
                        Labels = new() { [VmLabels.Pool] = "x" },
                        MergeLabels = true,
                    }
                )
        );
        VmMetadata byAdmin = await Admin.Vms.UpdateMetadataAsync(
            vm,
            new UpdateVmMetadataRequest
            {
                Labels = new() { [VmLabels.Pool] = "x" },
                MergeLabels = true,
            }
        );

        byOwner.Should().Be(HttpStatusCode.BadRequest);
        byAdmin.Labels.Should().Contain(VmLabels.Pool, "x");
    }

    [Fact]
    public async Task Only_the_owner_can_change_metadata()
    {
        string owner = NewUser(Permission.VmViewOwn);
        string sharedWith = NewUser(Permission.VmViewOwn);
        string stranger = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner);
        Resolve<VmSharingService>().ShareVm(vm, owner, sharedWith, [Permission.VmStart]);
        UpdateVmMetadataRequest change = new UpdateVmMetadataRequest
        {
            Labels = new() { ["x"] = "y" },
            MergeLabels = true,
        };

        (await StatusOfAsync(() => ClientFor(owner).Vms.UpdateMetadataAsync(vm, change)))
            .Should()
            .Be(HttpStatusCode.OK);
        (await StatusOfAsync(() => ClientFor(sharedWith).Vms.UpdateMetadataAsync(vm, change)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => ClientFor(stranger).Vms.UpdateMetadataAsync(vm, change)))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Users_only_see_their_own_vms_in_filtered_lists()
    {
        string alice = NewUser(Permission.VmViewOwn);
        string bob = NewUser(Permission.VmViewOwn);
        string tag = Fx.UniqueName("t");
        string vm = await CreateVmAsync(alice, new() { ["tag"] = tag });

        (await ClientFor(alice).Vms.ListAsync(new VmListFilter { Labels = { $"tag={tag}" } }))
            .Should()
            .ContainSingle();
        (await ClientFor(bob).Vms.ListAsync(new VmListFilter { Labels = { $"tag={tag}" } }))
            .Should()
            .BeEmpty();
        (await StatusOfAsync(() => ClientFor(bob).Vms.GetAsync(vm)))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Owner_and_state_filters_work()
    {
        string alice = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync(alice);

        (await Admin.Vms.ListAsync(new VmListFilter { Owner = alice }))
            .Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be(vm);
        (await Admin.Vms.ListAsync(new VmListFilter { State = "Running", Name = vm[..6] }))
            .Should()
            .Contain(v => v.Name == vm);
        (await Admin.Vms.ListAsync(new VmListFilter { State = "Off", Owner = alice }))
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task A_ttl_sets_an_expiry_and_can_be_cleared()
    {
        string vm = await CreateVmAsync();

        VmMetadata set = await Admin.Vms.UpdateMetadataAsync(
            vm,
            new UpdateVmMetadataRequest { TtlMinutes = 30 }
        );
        VmMetadata cleared = await Admin.Vms.UpdateMetadataAsync(
            vm,
            new UpdateVmMetadataRequest { ClearTtl = true }
        );

        set.ExpiresAt!.Value.Should()
            .BeCloseTo(DateTime.UtcNow.AddMinutes(30), TimeSpan.FromMinutes(1));
        (await Admin.Vms.GetAsync(vm)).ExpiresAt.Should().BeNull();
        cleared.ExpiresAt.Should().BeNull();
    }

    [Fact]
    public async Task Ttl_must_be_positive_and_is_capped_for_users()
    {
        string owner = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner);

        (
            await StatusOfAsync(() =>
                ClientFor(owner)
                    .Vms.UpdateMetadataAsync(vm, new UpdateVmMetadataRequest { TtlMinutes = -5 })
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                ClientFor(owner)
                    .Vms.UpdateMetadataAsync(
                        vm,
                        new UpdateVmMetadataRequest { TtlMinutes = 10_000_000 }
                    )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Vms_past_their_ttl_are_deleted_by_the_reaper()
    {
        string vm = await CreateVmAsync(ttlMinutes: 60);
        string keep = await CreateVmAsync(ttlMinutes: 600);
        Resolve<VmMetadataStore>().Update(vm, m => m.ExpiresAt = DateTime.UtcNow.AddMinutes(-1));
        VmExpiryService reaper = Fx
            .Services.GetServices<IHostedService>()
            .OfType<VmExpiryService>()
            .Single();

        int deleted = await reaper.ReapAsync();

        deleted.Should().BeGreaterThanOrEqualTo(1);
        (await Admin.Vms.ListAsync())
            .Should()
            .NotContain(v => v.Name == vm)
            .And.Contain(v => v.Name == keep);
        Resolve<VmMetadataStore>()
            .Get(vm)
            .Labels.Should()
            .BeEmpty(because: "metadata is removed with the VM");
    }

    [Fact]
    public async Task Renaming_a_vm_keeps_its_labels()
    {
        string vm = await CreateVmAsync(labels: new() { ["keep"] = "me" });
        string renamed = vm + "-r";

        await Admin.Vms.RenameAsync(vm, renamed);

        (await Admin.Vms.GetAsync(renamed)).Labels.Should().Contain("keep", "me");
    }

    [Fact]
    public async Task Deleting_a_vm_removes_it_from_lists()
    {
        string vm = await CreateVmAsync();

        await Admin.Vms.DeleteAsync(vm);

        (await Admin.Vms.ListAsync()).Should().NotContain(v => v.Name == vm);
        (await StatusOfAsync(() => Admin.Vms.GetAsync(vm))).Should().Be(HttpStatusCode.NotFound);
    }
}

public sealed class VmNetworkTests : IntegrationTestBase
{
    public VmNetworkTests(AgentFixture fixture)
        : base(fixture) { }

    private static int FreePort()
    {
        TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [Fact]
    public async Task Network_info_reports_ip_and_rdp_login()
    {
        string vm = await CreateVmAsync();

        VmNetworkInfo info = await Admin.Vms.GetNetworkAsync(vm);

        info.VmName.Should().Be(vm);
        info.IpAddress.Should().Be("127.0.0.1");
        info.IpAddresses.Should().Equal("127.0.0.1");
        info.State.Should().Be("Running");
        info.RdpProxyUsername.Should().Be($"{vm}:{AgentFixture.AdminUser}");
        info.Probes.Should().BeEmpty();
    }

    [Fact]
    public async Task Dns_name_and_vm_domain_login_are_used_when_a_suffix_is_configured()
    {
        string vm = await CreateVmAsync();
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "lab.example.com");

        VmNetworkInfo info = await Admin.Vms.GetNetworkAsync(vm);

        info.DnsName.Should().Be($"{vm}.lab.example.com");
        info.RdpProxyUsername.Should().Be("VM\\" + AgentFixture.AdminUser);
    }

    [Fact]
    public async Task Endpoints_are_stored_returned_and_listed_on_the_vm()
    {
        string vm = await CreateVmAsync();

        List<VmEndpoint> saved = await Admin.Vms.SetEndpointsAsync(
            vm,
            [
                new VmEndpoint
                {
                    Name = "sql",
                    Port = 1433,
                    Description = "database",
                },
                new VmEndpoint
                {
                    Name = "dns",
                    Port = 53,
                    Protocol = "UDP",
                },
            ]
        );

        saved.Should().HaveCount(2);
        saved[1].Protocol.Should().Be("udp");
        (await Admin.Vms.GetEndpointsAsync(vm)).Select(e => e.Name).Should().Equal("sql", "dns");
        (await Admin.Vms.GetAsync(vm)).Endpoints.Should().HaveCount(2);
        (await Admin.Vms.GetNetworkAsync(vm)).Endpoints.Should().HaveCount(2);
    }

    [Fact]
    public async Task Invalid_endpoints_are_rejected()
    {
        string vm = await CreateVmAsync();

        (
            await StatusOfAsync(() =>
                Admin.Vms.SetEndpointsAsync(vm, [new VmEndpoint { Name = "x", Port = 0 }])
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Vms.SetEndpointsAsync(vm, [new VmEndpoint { Name = "x", Port = 70000 }])
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Vms.SetEndpointsAsync(vm, [new VmEndpoint { Name = "", Port = 80 }])
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Vms.SetEndpointsAsync(
                    vm,
                    [
                        new VmEndpoint { Name = "a", Port = 80 },
                        new VmEndpoint { Name = "A", Port = 81 },
                    ]
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Probe_reports_open_and_closed_ports_with_latency()
    {
        string vm = await CreateVmAsync();
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int open = ((IPEndPoint)listener.LocalEndpoint).Port;
            int closed = FreePort();
            await Admin.Vms.SetEndpointsAsync(vm, [new VmEndpoint { Name = "svc", Port = open }]);

            VmNetworkInfo info = await Admin.Vms.GetNetworkAsync(vm, probe: true, ports: [closed]);

            info.Probes.Should().HaveCount(2);
            VmPortProbeResult svc = info.Probes.Single(p => p.Name == "svc");
            svc.Open.Should().BeTrue();
            svc.LatencyMs.Should().NotBeNull();
            info.Probes.Single(p => p.Port == closed).Open.Should().BeFalse();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Probe_without_ports_checks_rdp_and_winrm()
    {
        string vm = await CreateVmAsync();

        VmNetworkInfo info = await Admin.Vms.GetNetworkAsync(vm, probe: true);

        info.Probes.Select(p => p.Port).Should().BeEquivalentTo([3389, 5985]);
    }

    [Fact]
    public async Task Network_info_of_foreign_vms_is_hidden()
    {
        string vm = await CreateVmAsync();
        string stranger = NewUser(Permission.VmViewOwn);

        (await StatusOfAsync(() => ClientFor(stranger).Vms.GetNetworkAsync(vm)))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }
}
