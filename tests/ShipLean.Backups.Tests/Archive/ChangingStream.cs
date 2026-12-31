namespace ShipLean.Backups.Tests.Archive;

// A file that changes while it is copied: it states one length and gives all of its bytes, which may be more or fewer.
public sealed class ChangingStream(byte[] bytes, long stated) : MemoryStream(bytes, writable: false)
{
    public override long Length => stated;
}
