using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using VmManager.Agent.Services.Rdp.Web;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class ShareStoreTests
{
    private readonly FakeTimeProvider _time = new FakeTimeProvider(
        new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero)
    );

    [Fact]
    public void Create_RefusesMoreTokensThanTheSessionLimit()
    {
        ShareStore store = new ShareStore(_time);

        store.Create("s1", false, TimeSpan.FromHours(1), 2).Should().NotBeNull();
        store.Create("s1", false, TimeSpan.FromHours(1), 2).Should().NotBeNull();

        store.Create("s1", false, TimeSpan.FromHours(1), 2).Should().BeNull();
        store.Create("s2", false, TimeSpan.FromHours(1), 2).Should().NotBeNull();
    }

    [Fact]
    public void Create_CountsOnlyUnexpiredTokensTowardsTheLimit()
    {
        ShareStore store = new ShareStore(_time);
        store.Create("s1", false, TimeSpan.FromMinutes(5), 1).Should().NotBeNull();

        _time.Advance(TimeSpan.FromMinutes(6));

        store.Create("s1", false, TimeSpan.FromMinutes(5), 1).Should().NotBeNull();
    }

    [Fact]
    public void RemoveForSession_RevokesEveryTokenOfThatSessionOnly()
    {
        ShareStore store = new ShareStore(_time);
        string first = store.Create("s1", true, TimeSpan.FromHours(1), 5)!;
        string other = store.Create("s2", true, TimeSpan.FromHours(1), 5)!;

        store.RemoveForSession("s1");

        store.TryGet(first, out _).Should().BeFalse();
        store.TryGet(other, out _).Should().BeTrue();
        store.CountForSession("s1").Should().Be(0);
    }

    [Fact]
    public void TryGet_KeepsTheReadOnlyFlagOfTheGrant()
    {
        ShareStore store = new ShareStore(_time);
        string token = store.Create("s1", true, TimeSpan.FromHours(1), 5)!;

        store.TryGet(token, out Services.Rdp.Web.Models.ShareGrant grant).Should().BeTrue();

        grant.ReadOnly.Should().BeTrue();
        grant.SessionId.Should().Be("s1");
    }
}
