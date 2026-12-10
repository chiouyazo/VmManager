using System.Buffers;
using System.IO.Pipelines;

namespace VmManager.Agent.Services;

public sealed class DuplexPipeStream : Stream
{
    private readonly PipeReader _reader;
    private readonly PipeWriter _writer;

    // A PipeReader allows only one outstanding ReadAsync at a time and requires an
    // AdvanceTo between reads. SslStream (and reconnect/cancellation timing, seen with
    // Mac RDP clients) can otherwise trigger overlapping reads, which throw
    // "Reading is already in progress". Serialize reads to enforce the contract.
    private readonly SemaphoreSlim _readGate = new SemaphoreSlim(1, 1);

    public DuplexPipeStream(PipeReader reader, PipeWriter writer)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        _reader = reader;
        _writer = writer;
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    )
    {
        return await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        await _readGate.WaitAsync(cancellationToken);
        try
        {
            ReadResult result = await _reader.ReadAsync(cancellationToken);
            if (result.IsCanceled)
                throw new OperationCanceledException(cancellationToken);

            ReadOnlySequence<byte> sequence = result.Buffer;
            int bytesToCopy = (int)Math.Min(buffer.Length, sequence.Length);
            if (bytesToCopy > 0)
                sequence.Slice(0, bytesToCopy).CopyTo(buffer.Span[..bytesToCopy]);

            // Always advance (even for the EOF / zero-byte case) so the reader is left
            // in a valid state for the next read.
            _reader.AdvanceTo(sequence.GetPosition(bytesToCopy));

            return bytesToCopy;
        }
        finally
        {
            _readGate.Release();
        }
    }

    public override async Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    )
    {
        FlushResult result = await _writer.WriteAsync(
            new ReadOnlyMemory<byte>(buffer, offset, count),
            cancellationToken
        );
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        FlushResult result = await _writer.WriteAsync(buffer, cancellationToken);
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _writer.FlushAsync(cancellationToken);
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Use ReadAsync");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Use WriteAsync");

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Flush() { }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _readGate.Dispose();
        base.Dispose(disposing);
    }
}
