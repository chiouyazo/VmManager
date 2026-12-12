using FluentAssertions;
using VmManager.Agent.Services.Rdp;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class RdpTimeoutsTests
{
    [Fact]
    public async Task Stalled_read_is_cancelled_by_the_timeout_not_the_outer_token()
    {
        using CancellationTokenSource outer = new CancellationTokenSource();
        using CancellationTokenSource linked = RdpTimeouts.CreateLinked(
            outer.Token,
            TimeSpan.FromMilliseconds(100)
        );
        Stream stalled = new StallingStream();

        Func<Task> act = () => X224Handler.ReadPayloadAsync(stalled, linked.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        outer.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void Outer_cancellation_propagates_to_the_linked_token()
    {
        using CancellationTokenSource outer = new CancellationTokenSource();
        using CancellationTokenSource linked = RdpTimeouts.CreateLinked(
            outer.Token,
            TimeSpan.FromMinutes(5)
        );

        outer.Cancel();

        linked.IsCancellationRequested.Should().BeTrue();
    }

    private sealed class StallingStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
