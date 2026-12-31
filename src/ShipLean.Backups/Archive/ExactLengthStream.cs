namespace ShipLean.Backups;

// The next length bytes of source and no more, for a tar entry whose header already states that length. Bytes past it are
// left unread, and a source that ends before it throws what endedEarly makes. It seeks when source does; source stays
// open. Only Read is overridden (AG0022 forbids the pair), so Stream's ReadAsync runs it on the thread pool.
internal sealed class ExactLengthStream(Stream source, long length, Func<Exception> endedEarly) : Stream
{
    private readonly long _start = source.CanSeek ? source.Position : 0;
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => source.CanSeek;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _position;
        set
        {
            source.Position = _start + value;
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var wanted = Wanted(buffer.Length);
        return wanted == 0 ? 0 : Count(source.Read(buffer[..wanted]));
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => length + offset,
        };
        return _position;
    }

    public override void Flush()
    {
        // Nothing is ever written.
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Wanted(int room) => (int)Math.Clamp(length - _position, 0, room);

    private int Count(int read)
    {
        if (read == 0)
        {
            throw endedEarly();
        }

        _position += read;
        return read;
    }
}
