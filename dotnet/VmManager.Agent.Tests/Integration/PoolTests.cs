using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using VmManager.Agent.Features.Pools;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class PoolTests : IntegrationTestBase, IAsyncLifetime
{
    private readonly List<string> _poolIds = [];

    public PoolTests(AgentFixture fixture)
        : base(fixture) { }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (string id in _poolIds)
            await StatusOfAsync(() => Admin.Pools.DeleteAsync(id));
    }

    private async Task<PoolDefinition> NewPoolAsync(
        int target = 2,
        Action<PoolDefinition>? configure = null
    )
    {
        PoolDefinition pool = new PoolDefinition
        {
            Id = Fx.UniqueName("pool"),
            Name = "Test pool",
            Template = await EnsureTemplateAsync(),
            TargetSize = target,
            MemoryMb = 1024,
            CpuCount = 1,
            Labels = new() { ["kind"] = "ci" },
        };
        configure?.Invoke(pool);
        PoolDefinition created = await Admin.Pools.CreateAsync(pool);
        _poolIds.Add(created.Id);
        return created;
    }

    private async Task WaitReadyAsync(string poolId, int ready)
    {
        await AgentFixture.UntilAsync(
            async () => (await Admin.Pools.GetMetricsAsync(poolId)).Ready >= ready,
            seconds: 40,
            message: $"pool {poolId} did not reach {ready} ready VMs"
        );
    }

    [Fact]
    public async Task Pool_keeps_the_target_number_of_ready_vms()
    {
        PoolDefinition pool = await NewPoolAsync(2);

        await WaitReadyAsync(pool.Id, 2);

        PoolMetrics metrics = await Admin.Pools.GetMetricsAsync(pool.Id);
        metrics.Ready.Should().Be(2);
        metrics.Target.Should().Be(2);
        metrics.Warming.Should().Be(0);
        metrics.AverageWarmSeconds.Should().BeGreaterThan(0);
        List<PoolVmInfo> vms = await Admin.Pools.GetVmsAsync(pool.Id);
        vms.Should()
            .HaveCount(2)
            .And.OnlyContain(v => v.State == PoolVmState.Ready && v.ReadyAt != null);
        VmInstance first = await Admin.Vms.GetAsync(vms[0].VmName);
        first.Owner.Should().Be("pool:" + pool.Id);
        first.State.Should().Be("Running");
        first
            .Labels.Should()
            .Contain(VmLabels.Pool, pool.Id)
            .And.Contain(VmLabels.PoolState, "ready")
            .And.Contain("kind", "ci");
    }

    [Fact]
    public async Task Claim_hands_out_a_ready_vm_sets_owner_ttl_and_labels_and_refills()
    {
        string user = NewUser(Permission.PoolClaim, Permission.VmViewOwn);
        PoolDefinition pool = await NewPoolAsync(
            2,
            p =>
            {
                p.ClaimTtlMinutes = 90;
                p.ShellProfiles = ["steps"];
            }
        );
        await WaitReadyAsync(pool.Id, 2);

        ClaimPoolResponse claim = await ClientFor(user)
            .Pools.ClaimAsync(pool.Id, new ClaimPoolRequest { Labels = new() { ["pr"] = "5" } });

        claim.FromStock.Should().BeTrue();
        claim.Owner.Should().Be(user);
        claim.IpAddress.Should().Be("127.0.0.1");
        claim
            .ExpiresAt!.Value.Should()
            .BeCloseTo(DateTime.UtcNow.AddMinutes(90), TimeSpan.FromMinutes(1));
        claim
            .Labels.Should()
            .Contain("pr", "5")
            .And.Contain(VmLabels.Pool, pool.Id)
            .And.Contain(VmLabels.Profiles, "steps")
            .And.NotContainKey(VmLabels.PoolState);
        VmInstance vm = await ClientFor(user).Vms.GetAsync(claim.VmName);
        vm.Owner.Should().Be(user);
        await WaitReadyAsync(pool.Id, 2);
        PoolMetrics metrics = await Admin.Pools.GetMetricsAsync(pool.Id);
        metrics.Claimed.Should().Be(1);
        metrics.TotalClaims.Should().Be(1);
        metrics.ClaimsFromStock.Should().Be(1);
        metrics.AverageWaitMs.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task Claimed_vms_are_not_handed_out_twice()
    {
        PoolDefinition pool = await NewPoolAsync(2);
        await WaitReadyAsync(pool.Id, 2);

        Task<ClaimPoolResponse>[] claims = Enumerable
            .Range(0, 2)
            .Select(_ => Admin.Pools.ClaimAsync(pool.Id))
            .ToArray();
        ClaimPoolResponse[] results = await Task.WhenAll(claims);

        results.Select(r => r.VmName).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Claim_default_ttl_comes_from_the_agent_when_the_pool_has_none()
    {
        PoolDefinition pool = await NewPoolAsync(1);
        await WaitReadyAsync(pool.Id, 1);

        ClaimPoolResponse claim = await Admin.Pools.ClaimAsync(pool.Id);

        claim
            .ExpiresAt!.Value.Should()
            .BeCloseTo(DateTime.UtcNow.AddMinutes(1440), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Claim_on_an_empty_pool_conflicts_without_waiting()
    {
        PoolDefinition pool = await NewPoolAsync(0);
        HttpClient http = Http();

        HttpResponseMessage response = await SendJsonAsync(
            http,
            HttpMethod.Post,
            $"/api/pools/{pool.Id}/claim",
            new ClaimPoolRequest()
        );

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Headers.RetryAfter.Should().NotBeNull();
        (await Admin.Pools.GetMetricsAsync(pool.Id)).ClaimsTimedOut.Should().Be(1);
    }

    [Fact]
    public async Task Claim_can_wait_for_a_vm_that_is_still_warming()
    {
        PoolDefinition pool = await NewPoolAsync(1);
        await WaitReadyAsync(pool.Id, 1);
        await Admin.Pools.ClaimAsync(pool.Id);

        ClaimPoolResponse second = await Admin.Pools.ClaimAsync(
            pool.Id,
            new ClaimPoolRequest { WaitSeconds = 30 }
        );

        second.FromStock.Should().BeFalse();
        second.WaitedMs.Should().BeGreaterThanOrEqualTo(0);
        (await Admin.Pools.GetMetricsAsync(pool.Id)).TotalClaims.Should().Be(2);
    }

    [Fact]
    public async Task Claiming_needs_the_claim_permission()
    {
        PoolDefinition pool = await NewPoolAsync(0);
        string user = NewUser(Permission.VmViewOwn);

        (await StatusOfAsync(() => ClientFor(user).Pools.ClaimAsync(pool.Id)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => ClientFor(user).Pools.ListAsync()))
            .Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Pool_management_needs_the_manage_permission()
    {
        string user = NewUser(Permission.PoolClaim);
        PoolDefinition pool = await NewPoolAsync(0);
        VmManagerClient client = ClientFor(user);

        (await client.Pools.ListAsync()).Should().Contain(p => p.Id == pool.Id);
        (
            await StatusOfAsync(() =>
                client.Pools.CreateAsync(new PoolDefinition { Id = "x", Template = "t" })
            )
        )
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => client.Pools.DeleteAsync(pool.Id)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => client.Pools.GetVmsAsync(pool.Id)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Claim_cannot_set_another_owner_or_system_labels_for_ordinary_users()
    {
        PoolDefinition pool = await NewPoolAsync(1);
        await WaitReadyAsync(pool.Id, 1);
        string user = NewUser(Permission.PoolClaim, Permission.VmViewOwn);
        string other = NewUser(Permission.VmViewOwn);
        VmManagerClient client = ClientFor(user);

        (
            await StatusOfAsync(() =>
                client.Pools.ClaimAsync(pool.Id, new ClaimPoolRequest { Owner = other })
            )
        )
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (
            await StatusOfAsync(() =>
                client.Pools.ClaimAsync(
                    pool.Id,
                    new ClaimPoolRequest { Labels = new() { [VmLabels.Template] = "x" } }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        ClaimPoolResponse byAdmin = await Admin.Pools.ClaimAsync(
            pool.Id,
            new ClaimPoolRequest { Owner = other }
        );
        byAdmin.Owner.Should().Be(other);
    }

    [Fact]
    public async Task Quota_applies_to_claims()
    {
        PoolDefinition pool = await NewPoolAsync(2);
        await WaitReadyAsync(pool.Id, 2);
        string user = NewUser(Permission.PoolClaim, Permission.VmViewOwn);
        Resolve<UserService>().UpdateMaxVms(user, 1);
        VmManagerClient client = ClientFor(user);
        await client.Pools.ClaimAsync(pool.Id);

        (await StatusOfAsync(() => client.Pools.ClaimAsync(pool.Id)))
            .Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Disabled_pools_cannot_be_claimed_and_do_not_warm()
    {
        PoolDefinition pool = await NewPoolAsync(1, p => p.Enabled = false);
        await Task.Delay(2500);

        (await Admin.Pools.GetMetricsAsync(pool.Id)).Ready.Should().Be(0);
        (await StatusOfAsync(() => Admin.Pools.ClaimAsync(pool.Id)))
            .Should()
            .Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Unknown_pools_are_404()
    {
        (await StatusOfAsync(() => Admin.Pools.ClaimAsync("nope")))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => Admin.Pools.GetAsync("nope")))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => Admin.Pools.GetMetricsAsync("nope")))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => Admin.Pools.DeleteAsync("nope")))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Pool_definitions_are_validated()
    {
        string template = await EnsureTemplateAsync();

        (await StatusOfAsync(() => Admin.Pools.CreateAsync(new PoolDefinition { Id = "a1" })))
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Pools.CreateAsync(new PoolDefinition { Id = "a2", Template = "missing" })
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Pools.CreateAsync(
                    new PoolDefinition
                    {
                        Id = "a3",
                        Template = template,
                        TargetSize = 999,
                    }
                )
            )
        ).Should().Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Pools.CreateAsync(
                    new PoolDefinition
                    {
                        Id = "a4",
                        Template = template,
                        TargetSize = 3,
                        MaxSize = 1,
                    }
                )
            )
        ).Should().Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Pools.CreateAsync(new PoolDefinition { Id = "Bad Id!", Template = template })
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Pools.CreateAsync(
                    new PoolDefinition
                    {
                        Id = "a5",
                        Template = template,
                        MemoryMb = 0,
                    }
                )
            )
        ).Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Duplicate_pool_ids_conflict()
    {
        PoolDefinition pool = await NewPoolAsync(0);

        (
            await StatusOfAsync(() =>
                Admin.Pools.CreateAsync(
                    new PoolDefinition { Id = pool.Id, Template = pool.Template }
                )
            )
        )
            .Should()
            .Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Pool_labels_cannot_use_system_keys()
    {
        PoolDefinition pool = await NewPoolAsync(
            0,
            p => p.Labels = new() { [VmLabels.Pool] = "x", ["ok"] = "1" }
        );

        pool.Labels.Should().ContainKey("ok").And.NotContainKey(VmLabels.Pool);
    }

    [Fact]
    public async Task Lowering_the_target_removes_surplus_ready_vms()
    {
        PoolDefinition pool = await NewPoolAsync(3);
        await WaitReadyAsync(pool.Id, 3);

        pool.TargetSize = 1;
        await Admin.Pools.UpdateAsync(pool);

        await AgentFixture.UntilAsync(
            async () => (await Admin.Pools.GetMetricsAsync(pool.Id)).Ready == 1,
            30
        );
    }

    [Fact]
    public async Task Deleting_a_pool_removes_idle_vms_but_keeps_claimed_ones()
    {
        PoolDefinition pool = await NewPoolAsync(2);
        await WaitReadyAsync(pool.Id, 2);
        ClaimPoolResponse claimed = await Admin.Pools.ClaimAsync(pool.Id);
        await WaitReadyAsync(pool.Id, 2);
        List<string> idle = (await Admin.Pools.GetVmsAsync(pool.Id))
            .Where(v => v.State == PoolVmState.Ready)
            .Select(v => v.VmName)
            .ToList();

        await Admin.Pools.DeleteAsync(pool.Id);

        List<VmInstance> vms = await Admin.Vms.ListAsync();
        vms.Should().Contain(v => v.Name == claimed.VmName);
        vms.Select(v => v.Name).Should().NotContain(idle);
        (await StatusOfAsync(() => Admin.Pools.GetAsync(pool.Id)))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Failed_warm_ups_are_counted_and_leave_no_vms_behind()
    {
        PoolDefinition pool = await NewPoolAsync(
            1,
            p =>
            {
                p.Template = "";
                p.Image = "image-that-does-not-exist";
            }
        );

        await AgentFixture.UntilAsync(
            async () => (await Admin.Pools.GetMetricsAsync(pool.Id)).WarmFailures >= 1,
            30
        );

        PoolMetrics metrics = await Admin.Pools.GetMetricsAsync(pool.Id);
        metrics.LastError.Should().Contain("image-that-does-not-exist");
        metrics.Ready.Should().Be(0);
        (await Admin.Pools.GetVmsAsync(pool.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task Image_based_pools_warm_from_a_local_image()
    {
        PoolDefinition pool = await NewPoolAsync(
            1,
            p =>
            {
                p.Template = "";
                p.Image = "test-image";
            }
        );

        await WaitReadyAsync(pool.Id, 1);

        (await Admin.Pools.GetVmsAsync(pool.Id))
            .Should()
            .ContainSingle()
            .Which.State.Should()
            .Be(PoolVmState.Ready);
    }

    [PowerShellFact]
    public async Task Warm_up_scripts_run_before_a_vm_becomes_ready()
    {
        string marker = Path.Combine(
            Path.GetTempPath(),
            "vmm-warm-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            PoolDefinition pool = await NewPoolAsync(
                1,
                p => p.WarmupScript = $"Set-Content -Path '{marker}' -Value 'warm'"
            );

            await WaitReadyAsync(pool.Id, 1);

            File.Exists(marker).Should().BeTrue();
        }
        finally
        {
            File.Delete(marker);
        }
    }

    [PowerShellFact]
    public async Task Failing_warm_up_scripts_mark_the_attempt_as_failed()
    {
        PoolDefinition pool = await NewPoolAsync(1, p => p.WarmupScript = "exit 9");

        await AgentFixture.UntilAsync(
            async () => (await Admin.Pools.GetMetricsAsync(pool.Id)).WarmFailures >= 1,
            40
        );

        (await Admin.Pools.GetMetricsAsync(pool.Id)).Ready.Should().Be(0);
    }

    [Fact]
    public async Task Pool_events_are_published()
    {
        long since = Resolve<VmManager.Agent.Features.Events.EventBus>().LastId;
        PoolDefinition pool = await NewPoolAsync(1);
        await WaitReadyAsync(pool.Id, 1);
        await Admin.Pools.ClaimAsync(pool.Id);

        List<VmEvent> events = await Admin.Events.GetRecentAsync(
            since,
            new EventFilter { PoolId = pool.Id }
        );

        events
            .Select(e => e.Type)
            .Should()
            .Contain([VmEventTypes.PoolReady, VmEventTypes.PoolClaimed]);
    }

    [Fact]
    public async Task Metrics_list_covers_all_pools()
    {
        PoolDefinition pool = await NewPoolAsync(0);

        List<PoolMetrics> all = await Admin.Pools.ListMetricsAsync();

        all.Should().Contain(m => m.PoolId == pool.Id);
    }

    [Fact]
    public async Task Replenish_can_be_triggered()
    {
        PoolDefinition pool = await NewPoolAsync(0);

        await Admin.Pools.ReplenishAsync(pool.Id);

        (await StatusOfAsync(() => Admin.Pools.ReplenishAsync("nope")))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Prometheus_endpoint_exposes_pool_gauges()
    {
        PoolDefinition pool = await NewPoolAsync(1);
        await WaitReadyAsync(pool.Id, 1);
        HttpClient http = Http();

        string text = await http.GetStringAsync("/metrics/pools");

        text.Should().Contain($"vmmanager_pool_ready{{pool=\"{pool.Id}\"}} 1");
        text.Should().Contain($"vmmanager_pool_target{{pool=\"{pool.Id}\"}} 1");
        text.Should().Contain("# TYPE vmmanager_pool_claims_total counter");
    }

    [Fact]
    public async Task Prometheus_endpoint_needs_the_manage_permission()
    {
        string user = NewUser(Permission.PoolClaim);

        HttpResponseMessage response = await Http(user).GetAsync("/metrics/pools");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Claimed_vms_expire_through_their_ttl()
    {
        PoolDefinition pool = await NewPoolAsync(1);
        await WaitReadyAsync(pool.Id, 1);
        ClaimPoolResponse claim = await Admin.Pools.ClaimAsync(
            pool.Id,
            new ClaimPoolRequest { TtlMinutes = 5 }
        );
        Resolve<VmManager.Agent.Features.Network.VmMetadataStore>()
            .Update(claim.VmName, m => m.ExpiresAt = DateTime.UtcNow.AddMinutes(-1));
        VmManager.Agent.Features.Network.VmExpiryService reaper = Fx
            .Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<VmManager.Agent.Features.Network.VmExpiryService>()
            .Single();

        await reaper.ReapAsync();

        (await Admin.Vms.ListAsync()).Should().NotContain(v => v.Name == claim.VmName);
    }
}
