namespace ShipLean.Backups.Testing.Copying;

// Stands in for a database: CopyAsync writes the given bytes and leaves output open, or throws what Fail was given.
public sealed class FakeBackupDatabase(byte[]? content = null, string extension = "dump") : IBackupDatabase
{
    private readonly byte[] _content = content ?? "PGDMP-FAKE"u8.ToArray();
    private Exception? _failure;

    public string Extension => extension;

    // A DatabaseCopyException for a failed copy, anything else for the unexpected. Every copy from then on fails.
    public void Fail(Exception error) => _failure = error;

    public async Task CopyAsync(Stream output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_failure is not null)
        {
            throw _failure;
        }

        await output.WriteAsync(_content, cancellationToken);
    }
}
