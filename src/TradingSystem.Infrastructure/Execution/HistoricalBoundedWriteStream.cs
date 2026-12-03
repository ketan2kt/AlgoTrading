namespace TradingSystem.Infrastructure.Execution;

// Bound expanded metadata during serialization, not only when reopening it.
internal sealed class HistoricalBoundedWriteStream(Stream target, long maximumBytes) : Stream
{
    private long written;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => written;
    public override long Position { get => written; set => throw new NotSupportedException(); }
    public override void Flush() => target.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => target.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) { Account(count); target.Write(buffer, offset, count); }
    public override void Write(ReadOnlySpan<byte> buffer) { Account(buffer.Length); target.Write(buffer); }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    { Account(buffer.Length); return target.WriteAsync(buffer, cancellationToken); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    { Account(count); return target.WriteAsync(buffer, offset, count, cancellationToken); }
    private void Account(int count)
    {
        if (written > maximumBytes - count) throw new InvalidDataException("Replay checkpoint expanded capacity exceeded.");
        written += count;
    }
}
