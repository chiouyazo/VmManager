using System.Security.Claims;
using FluentAssertions;
using VmManager.Agent.Auth;
using VmManager.Agent.Services;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class GuacAccessCheckerTests : IntegrationTestBase
{
    public GuacAccessCheckerTests(AgentFixture fixture)
        : base(fixture) { }

    private ClaimsPrincipal PrincipalOf(string user) =>
        UserPrincipalFactory.Create(Resolve<UserService>().GetByUsername(user)!);

    [Fact]
    public void Admin_can_connect_and_is_active()
    {
        GuacAccessChecker checker = Resolve<GuacAccessChecker>();
        ClaimsPrincipal admin = PrincipalOf(AgentFixture.AdminUser);

        checker.IsAccountActive(admin).Should().BeTrue();
        checker.CanStillConnect(admin, "any-vm").Should().BeTrue();
    }

    [Fact]
    public void Deleted_user_is_no_longer_active_or_allowed()
    {
        GuacAccessChecker checker = Resolve<GuacAccessChecker>();
        string user = Fx.CreateUser(permissions: [Permission.RdpConnect]);
        string vm = Fx.UniqueName("vm");
        Resolve<VmOwnershipService>().SetOwner(vm, user);
        ClaimsPrincipal principal = PrincipalOf(user);
        checker.CanStillConnect(principal, vm).Should().BeTrue();

        Resolve<UserService>().DeleteUser(user);

        checker.IsAccountActive(principal).Should().BeFalse();
        checker.CanStillConnect(principal, vm).Should().BeFalse();
    }

    [Fact]
    public void Revoked_permission_is_noticed_although_the_old_claims_still_hold_it()
    {
        GuacAccessChecker checker = Resolve<GuacAccessChecker>();
        string user = Fx.CreateUser(permissions: [Permission.RdpConnect]);
        string vm = Fx.UniqueName("vm");
        Resolve<VmOwnershipService>().SetOwner(vm, user);
        ClaimsPrincipal stale = PrincipalOf(user);

        Resolve<UserService>().UpdatePermissions(user, []);

        checker.CanStillConnect(stale, vm).Should().BeFalse();
        checker.IsAccountActive(stale).Should().BeTrue();
    }

    [Fact]
    public void Lost_ownership_is_noticed()
    {
        GuacAccessChecker checker = Resolve<GuacAccessChecker>();
        string user = Fx.CreateUser(permissions: [Permission.RdpConnect]);
        string vm = Fx.UniqueName("vm");
        Resolve<VmOwnershipService>().SetOwner(vm, user);
        ClaimsPrincipal principal = PrincipalOf(user);

        Resolve<VmOwnershipService>().SetOwner(vm, AgentFixture.AdminUser);

        checker.CanStillConnect(principal, vm).Should().BeFalse();
    }
}
