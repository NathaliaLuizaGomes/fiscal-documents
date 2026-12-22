namespace FiscalDocuments.Api.Uploads;

internal enum UploadReadLimitKind
{
    Request,
    XmlDocument
}

internal sealed class UploadReadLimitExceededException(UploadReadLimitKind kind)
    : Exception("The upload exceeded a configured size limit.")
{
    public UploadReadLimitKind Kind { get; } = kind;
}

internal sealed class LimitedReadStream(Stream inner, long maximumBytes, UploadReadLimitKind limitKind) : Stream
{
    private long bytesRead;

    public long BytesRead => bytesRead;

    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer[..GetReadLength(buffer.Length)]);
        return TrackRead(read);
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(
            buffer[..GetReadLength(buffer.Length)],
            cancellationToken).ConfigureAwait(false);
        return TrackRead(read);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int GetReadLength(int requestedLength)
    {
        if (requestedLength == 0)
        {
            return 0;
        }

        var remainingWithProbeByte = maximumBytes - bytesRead + 1;
        return (int)Math.Min(requestedLength, remainingWithProbeByte);
    }

    private int TrackRead(int read)
    {
        bytesRead += read;
        if (bytesRead > maximumBytes)
        {
            throw new UploadReadLimitExceededException(limitKind);
        }

        return read;
    }
}
