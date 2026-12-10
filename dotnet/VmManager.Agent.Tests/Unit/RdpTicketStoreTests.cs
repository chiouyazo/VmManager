using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using VmManager.Agent.Features.Rdp;
using VmManager.Agent.Services.Rdp.Crypto;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class RdpTicketStoreTests
{
    private readonly FakeTimeProvider _time = new FakeTimeProvider(
        new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero)
    );

    private RdpTicketStore NewStore() => new RdpTicketStore(_time);

    private static RdpTicketIssue Issue(
        RdpTicketStore store,
        string vm = "vm1",
        string user = "alice@example.com",
        string issuedBy = "svc:agent",
        int? ttl = null
    ) => store.Issue(vm, user, issuedBy, ttl)!;

    [Fact]
    public void Issue_ReturnsReservedUsernameAndLongRandomSecret()
    {
        RdpTicketStore store = NewStore();

        RdpTicketIssue first = Issue(store);
        RdpTicketIssue second = Issue(store);

        first.Username.Should().StartWith(RdpTicketStore.UsernamePrefix);
        first.Username.Should().NotBe(second.Username);
        first.Secret.Should().NotBe(second.Secret);
        Convert
            .FromBase64String(PadBase64(first.Secret))
            .Length.Should()
            .BeGreaterThanOrEqualTo(32);
    }

    [Fact]
    public void Issue_DefaultTtlIsSixtySeconds()
    {
        RdpTicketIssue ticket = Issue(NewStore());

        ticket.ExpiresAt.Should().Be(_time.GetUtcNow().AddSeconds(60));
    }

    [Theory]
    [InlineData(9999, 300)]
    [InlineData(301, 300)]
    [InlineData(300, 300)]
    [InlineData(5, 5)]
    public void Issue_CapsTtlAtFiveMinutes(int requested, int expectedSeconds)
    {
        RdpTicketIssue ticket = Issue(NewStore(), ttl: requested);

        ticket.ExpiresAt.Should().Be(_time.GetUtcNow().AddSeconds(expectedSeconds));
    }

    [Fact]
    public void GetNtHash_ReturnsTheNtHashOfTheSecret()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store);

        byte[]? hash = store.GetNtHash(ticket.Username);

        hash.Should().Equal(Md4.ComputeNtHash(ticket.Secret));
    }

    [Fact]
    public void GetNtHash_AcceptsDomainPrefixedUsername()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store);

        store.GetNtHash("VM\\" + ticket.Username).Should().NotBeNull();
    }

    [Fact]
    public void GetNtHash_UnknownTicket_ReturnsNull()
    {
        NewStore().GetNtHash("rdpticket-0000000000000000").Should().BeNull();
    }

    [Fact]
    public void TryConsume_ReturnsBoundVmAndUser()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store, "vm1", "alice@example.com");

        RdpTicketResult result = store.TryConsume(ticket.Username, "vm1", out RdpTicketBinding? b);

        result.Should().Be(RdpTicketResult.Accepted);
        b.Should().Be(new RdpTicketBinding("vm1", "alice@example.com"));
    }

    [Fact]
    public void Peek_ReturnsBindingWithoutUsingTheTicketUp()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store, "vm1", "alice@example.com");

        store
            .Peek(ticket.Username, "vm1", out RdpTicketBinding? first)
            .Should()
            .Be(RdpTicketResult.Accepted);
        store.Peek(ticket.Username, "vm1", out _).Should().Be(RdpTicketResult.Accepted);

        first.Should().Be(new RdpTicketBinding("vm1", "alice@example.com"));
        store.TryConsume(ticket.Username, "vm1", out _).Should().Be(RdpTicketResult.Accepted);
        store.Peek(ticket.Username, "vm1", out _).Should().Be(RdpTicketResult.Unknown);
    }

    [Fact]
    public void Peek_WrongVm_IsRefusedAndKeepsTheTicket()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store);

        store.Peek(ticket.Username, "other-vm", out _).Should().Be(RdpTicketResult.WrongVm);
        store.Peek(ticket.Username, "vm1", out _).Should().Be(RdpTicketResult.Accepted);
    }

    [Fact]
    public void Peek_UnknownTicket_IsUnknown()
    {
        NewStore()
            .Peek("rdpticket-0000000000000000", "vm1", out _)
            .Should()
            .Be(RdpTicketResult.Unknown);
    }

    [Fact]
    public void TryConsume_VmNameIsCaseInsensitive()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store, "Vm1");

        store.TryConsume(ticket.Username, "vM1", out _).Should().Be(RdpTicketResult.Accepted);
    }

    [Fact]
    public void TryConsume_SecondUse_IsRejected()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store);
        store.TryConsume(ticket.Username, "vm1", out _);

        RdpTicketResult again = store.TryConsume(ticket.Username, "vm1", out RdpTicketBinding? b);

        again.Should().Be(RdpTicketResult.Unknown);
        b.Should().BeNull();
        store.GetNtHash(ticket.Username).Should().BeNull();
    }

    [Fact]
    public void TryConsume_Expired_IsRejectedAndRemoved()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store, ttl: 30);
        _time.Advance(TimeSpan.FromSeconds(31));

        store.GetNtHash(ticket.Username).Should().BeNull();
        store.TryConsume(ticket.Username, "vm1", out _).Should().Be(RdpTicketResult.Unknown);
    }

    [Fact]
    public void TryConsume_AtExpiryInstant_IsRejected()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store, ttl: 30);
        _time.Advance(TimeSpan.FromSeconds(30));

        store.TryConsume(ticket.Username, "vm1", out _).Should().Be(RdpTicketResult.Unknown);
    }

    [Fact]
    public void TryConsume_WrongVm_IsRejectedAndTicketStaysUsable()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store, "vm1");

        store
            .TryConsume(ticket.Username, "other-vm", out RdpTicketBinding? b)
            .Should()
            .Be(RdpTicketResult.WrongVm);

        b.Should().BeNull();
        store.TryConsume(ticket.Username, "vm1", out _).Should().Be(RdpTicketResult.Accepted);
    }

    [Fact]
    public void TryConsume_ConcurrentAttempts_OnlyOneWins()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store);
        int accepted = 0;

        Parallel.For(
            0,
            64,
            attempt =>
            {
                if (store.TryConsume(ticket.Username, "vm1", out _) == RdpTicketResult.Accepted)
                    Interlocked.Increment(ref accepted);
            }
        );

        accepted.Should().Be(1);
    }

    [Fact]
    public void RecordFailure_AfterMaxAttempts_InvalidatesTheTicket()
    {
        RdpTicketStore store = NewStore();
        RdpTicketIssue ticket = Issue(store);

        for (int i = 0; i < RdpTicketStore.MaxFailedAttempts - 1; i++)
            store.RecordFailure(ticket.Username);
        store.GetNtHash(ticket.Username).Should().NotBeNull();

        store.RecordFailure(ticket.Username);

        store.GetNtHash(ticket.Username).Should().BeNull();
        store.TryConsume(ticket.Username, "vm1", out _).Should().Be(RdpTicketResult.Unknown);
    }

    [Fact]
    public void PurgeExpired_RemovesOnlyExpiredTickets()
    {
        RdpTicketStore store = NewStore();
        Issue(store, ttl: 10);
        Issue(store, ttl: 10);
        RdpTicketIssue keep = Issue(store, ttl: 200);
        _time.Advance(TimeSpan.FromSeconds(11));

        int removed = store.PurgeExpired();

        removed.Should().Be(2);
        store.ActiveCount.Should().Be(1);
        store.GetNtHash(keep.Username).Should().NotBeNull();
    }

    [Fact]
    public void Issue_PurgesExpiredTicketsOnTheWay()
    {
        RdpTicketStore store = NewStore();
        for (int i = 0; i < 5; i++)
            Issue(store, ttl: 10);
        _time.Advance(TimeSpan.FromSeconds(11));

        Issue(store);

        store.ActiveCount.Should().Be(1);
    }

    [Fact]
    public void Issue_BeyondActiveLimitPerCaller_ReturnsNull()
    {
        RdpTicketStore store = NewStore();
        for (int i = 0; i < RdpTicketStore.MaxActivePerOwner; i++)
            Issue(store, issuedBy: "svc:a");

        store.Issue("vm1", "alice@example.com", "svc:a", null).Should().BeNull();
        store.Issue("vm1", "alice@example.com", "svc:b", null).Should().NotBeNull();
    }

    [Fact]
    public void ToString_DoesNotLeakTheSecret()
    {
        RdpTicketIssue ticket = Issue(NewStore());

        ticket.ToString().Should().NotContain(ticket.Secret);
    }

    [Theory]
    [InlineData("alice@example.com")]
    [InlineData("VM\\alice@example.com")]
    [InlineData("admin")]
    [InlineData("")]
    public void IsTicketUsername_RegularLogins_AreNotTickets(string username)
    {
        RdpTicketStore.IsTicketUsername(username).Should().BeFalse();
        NewStore().GetNtHash(username).Should().BeNull();
    }

    [Theory]
    [InlineData("rdpticket-0123456789abcdef", "rdpticket-0123456789abcdef")]
    [InlineData("VM\\rdpticket-0123456789abcdef", "rdpticket-0123456789abcdef")]
    [InlineData("RDPTICKET-0123456789ABCDEF", "RDPTICKET-0123456789ABCDEF")]
    public void ExtractTicketUsername_StripsDomain(string username, string expected)
    {
        RdpTicketStore.ExtractTicketUsername(username).Should().Be(expected);
    }

    private static string PadBase64(string value)
    {
        string padded = value.Replace('-', '+').Replace('_', '/');
        return padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
    }
}
