namespace ShipLean.Backups.Testing.Copying;

// A stream that is read forward, asynchronously, and nothing else: no seeking, no writing, no synchronous reads. Its
// reader overrides ReadAsync. It is the base of this package's GatedStream and not one for apps to derive from.
public abstract class ForwardOnlyStream : Stream
{
    private protected ForwardOnlyStream()
    {
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read this stream asynchronously.");

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
