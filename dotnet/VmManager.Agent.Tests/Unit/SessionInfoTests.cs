using FluentAssertions;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class SessionInfoTests
{
    [Fact]
    public void DisconnectJoiners_CancelsTheCurrentJoinersAndHandsOutAFreshToken()
    {
        SessionInfo session = new SessionInfo("t", "vm", "owner");
        CancellationToken before = session.JoinersToken;

        session.DisconnectJoiners();

        before.IsCancellationRequested.Should().BeTrue();
        session.JoinersToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void Close_LeavesEveryLaterJoinerCancelled()
    {
        SessionInfo session = new SessionInfo("t", "vm", "owner");

        session.Close();

        session.JoinersToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void ReadOnly_IsTakenFromTheOwnersTarget()
    {
        new SessionInfo("t", "vm", "owner", true).ReadOnly.Should().BeTrue();
        new SessionInfo("t", "vm", "owner").ReadOnly.Should().BeFalse();
    }
}
