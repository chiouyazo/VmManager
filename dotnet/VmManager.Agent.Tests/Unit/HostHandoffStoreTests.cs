using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using VmManager.Agent.Auth;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class HostHandoffStoreTests
{
    private readonly FakeTimeProvider _time = new FakeTimeProvider(
        new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero)
    );

    [Fact]
    public void Redeem_ReturnsTheUserForTheBoundHostOnce()
    {
        HostHandoffStore store = new HostHandoffStore(_time);
        string token = store.Create("max", "Demo.vm.example.com");

        store.TryRedeem(token, "demo.vm.example.com", out string username).Should().BeTrue();
        username.Should().Be("max");
        store.TryRedeem(token, "demo.vm.example.com", out _).Should().BeFalse();
    }

    [Fact]
    public void Redeem_RejectsAnotherHostAndConsumesTheToken()
    {
        HostHandoffStore store = new HostHandoffStore(_time);
        string token = store.Create("max", "a.vm.example.com");

        store.TryRedeem(token, "b.vm.example.com", out _).Should().BeFalse();
        store.TryRedeem(token, "a.vm.example.com", out _).Should().BeFalse();
    }

    [Fact]
    public void Redeem_RejectsExpiredAndUnknownTokens()
    {
        HostHandoffStore store = new HostHandoffStore(_time);
        string token = store.Create("max", "a.vm.example.com");

        _time.Advance(TimeSpan.FromSeconds(31));

        store.TryRedeem(token, "a.vm.example.com", out _).Should().BeFalse();
        store.TryRedeem("nope", "a.vm.example.com", out _).Should().BeFalse();
        store.TryRedeem(null, "a.vm.example.com", out _).Should().BeFalse();
    }
}
