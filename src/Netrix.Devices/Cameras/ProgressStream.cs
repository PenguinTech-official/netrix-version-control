namespace Netrix.Devices.Cameras;

/// <summary>Read-only wrapper that reports how many bytes have been read (for upload progress).</summary>
internal sealed class ProgressStream(Stream inner, long length, Action<long, long> onProgress) : Stream
{
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => inner.Position;
        set
        {
            // HttpClient rewinds the body when it has to resend it after the Digest challenge.
            inner.Position = value;
            _read = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Track(inner.Read(buffer, offset, count));

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        Track(await inner.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        Track(await inner.ReadAsync(buffer, ct).ConfigureAwait(false));

    private int Track(int n)
    {
        _read += n;
        onProgress(_read, length);
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var p = inner.Seek(offset, origin);
        _read = p;
        return p;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
