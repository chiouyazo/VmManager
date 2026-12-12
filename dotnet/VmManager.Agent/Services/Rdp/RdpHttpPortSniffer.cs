using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using Microsoft.AspNetCore.Connections;
using Serilog;

namespace VmManager.Agent.Services.Rdp;

public sealed class RdpHttpPortSniffer
{
    private const byte TpktVersion = 0x03;

    private readonly Func<RdpCredSspConnectionHandler> _handler;
    private readonly Func<RdpConnectionLimiter> _limiter;

    public RdpHttpPortSniffer(
        Func<RdpCredSspConnectionHandler> handler,
        Func<RdpConnectionLimiter> limiter
    )
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(limiter);
        _handler = handler;
        _limiter = limiter;
    }

    public async Task InvokeAsync(ConnectionContext context, ConnectionDelegate next)
    {
        PipeReader input = context.Transport.Input;
        ReadResult result;
        try
        {
            using CancellationTokenSource firstByteCts = RdpTimeouts.CreateLinked(
                context.ConnectionClosed,
                RdpTimeouts.FirstByte
            );
            result = await input.ReadAsync(firstByteCts.Token);
        }
        catch (OperationCanceledException)
        {
            context.Abort();
            return;
        }

        ReadOnlySequence<byte> buffer = result.Buffer;
        bool isRdp = buffer.Length > 0 && buffer.FirstSpan[0] == TpktVersion;
        input.AdvanceTo(buffer.Start);

        if (!isRdp)
        {
            await next(context);
            return;
        }

        string? address = (context.RemoteEndPoint as IPEndPoint)?.Address.ToString();
        using IDisposable? lease = _limiter().TryAcquire(address);
        if (lease == null)
        {
            Log.Warning(
                "RDP on HTTP port at capacity; rejecting connection from {Remote}",
                address
            );
            context.Abort();
            return;
        }

        DuplexPipeStream stream = new DuplexPipeStream(input, context.Transport.Output);
        await _handler().HandleConnectionAsync(stream, address, context.ConnectionClosed);
    }
}
