using FluentAssertions;
using VmManager.Agent.Services.Rdp;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class RdpConnectionLimiterTests
{
    [Fact]
    public void Total_limit_is_enforced_and_released_on_dispose()
    {
        RdpConnectionLimiter limiter = new RdpConnectionLimiter(2, 0);

        IDisposable? a = limiter.TryAcquire("1.1.1.1");
        IDisposable? b = limiter.TryAcquire("2.2.2.2");

        a.Should().NotBeNull();
        b.Should().NotBeNull();
        limiter.TryAcquire("3.3.3.3").Should().BeNull();

        a!.Dispose();
        a.Dispose();
        limiter.Active.Should().Be(1);
        limiter.TryAcquire("3.3.3.3").Should().NotBeNull();
    }

    [Fact]
    public void Per_address_limit_is_enforced()
    {
        RdpConnectionLimiter limiter = new RdpConnectionLimiter(100, 2);

        IDisposable? a = limiter.TryAcquire("1.1.1.1");
        IDisposable? b = limiter.TryAcquire("1.1.1.1");

        limiter.TryAcquire("1.1.1.1").Should().BeNull();
        limiter.TryAcquire("2.2.2.2").Should().NotBeNull();

        a!.Dispose();
        limiter.TryAcquire("1.1.1.1").Should().NotBeNull();
        b!.Dispose();
    }
}
