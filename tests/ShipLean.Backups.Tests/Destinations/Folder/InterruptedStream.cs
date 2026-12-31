namespace ShipLean.Backups.Tests.Destinations.Folder;

// Gives "half", then does what it was told before the content goes on to end. An action that throws breaks the content.
internal sealed class InterruptedStream(Action interrupt) : Stream
{
    private int _reads;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_reads++ == 0)
        {
            "half"u8.CopyTo(buffer.AsSpan(offset, count));
            return 4;
        }

        if (_reads == 2)
        {
            interrupt();
        }

        return 0;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
