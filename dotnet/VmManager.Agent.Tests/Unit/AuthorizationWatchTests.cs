using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class AuthorizationWatchTests
{
    private readonly FakeTimeProvider _time = new FakeTimeProvider(
        new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero)
    );

    [Fact]
    public async Task Reports_revocation_at_the_first_check_after_access_is_lost()
    {
        bool authorized = true;
        int checks = 0;
        Task<bool> watch = AuthorizationWatch.WaitForRevocationAsync(
            () =>
            {
                Interlocked.Increment(ref checks);
                return Volatile.Read(ref authorized);
            },
            TimeSpan.FromSeconds(30),
            _time,
            CancellationToken.None
        );

        _time.Advance(TimeSpan.FromSeconds(30));
        while (Volatile.Read(ref checks) < 1)
            await Task.Delay(10);
        await Task.Delay(100);
        watch.IsCompleted.Should().BeFalse();

        Volatile.Write(ref authorized, false);
        _time.Advance(TimeSpan.FromSeconds(30));

        (await watch.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        checks.Should().Be(2);
    }

    [Fact]
    public async Task Stops_quietly_when_cancelled()
    {
        using CancellationTokenSource cts = new CancellationTokenSource();
        Task<bool> watch = AuthorizationWatch.WaitForRevocationAsync(
            () => true,
            TimeSpan.FromSeconds(30),
            _time,
            cts.Token
        );

        await cts.CancelAsync();

        await FluentActions
            .Awaiting(() => watch.WaitAsync(TimeSpan.FromSeconds(5)))
            .Should()
            .ThrowAsync<OperationCanceledException>();
    }
}
