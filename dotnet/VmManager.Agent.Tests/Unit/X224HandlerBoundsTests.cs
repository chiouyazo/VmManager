using FluentAssertions;
using VmManager.Agent.Services.Rdp;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class X224HandlerBoundsTests
{
    [Fact]
    public async Task Tpkt_with_too_small_length_is_rejected()
    {
        using MemoryStream stream = new MemoryStream(new byte[] { 0x03, 0x00, 0x00, 0x02 });

        Func<Task> act = () => X224Handler.ReadPayloadAsync(stream, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Oversized_asn1_length_is_rejected_before_allocation()
    {
        using MemoryStream stream = new MemoryStream(
            new byte[] { 0x30, 0x84, 0x7F, 0xFF, 0xFF, 0xFF }
        );

        Func<Task> act = () => X224Handler.ReadAvailableAsync(stream, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Small_asn1_message_is_read_completely()
    {
        using MemoryStream stream = new MemoryStream(new byte[] { 0x30, 0x02, 0xAA, 0xBB });

        byte[] result = await X224Handler.ReadAvailableAsync(stream, CancellationToken.None);

        result.Should().Equal(0x30, 0x02, 0xAA, 0xBB);
    }
}
