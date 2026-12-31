using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Cli;

// Writes all the plain bytes and only then fails, as the real cipher does for a file that is cut short: it throws what
// fail makes, which may cancel first.
public sealed class FailingAfterWriteCipher(Func<Exception> fail) : IBackupCipher
{
    private readonly PassThroughBackupCipher _inner = new();

    public Stream OpenEncryptor(Stream output, string passphrase) => _inner.OpenEncryptor(output, passphrase);

    public async Task DecryptAsync(Stream encrypted, Stream output, string passphrase, CancellationToken cancellationToken)
    {
        await _inner.DecryptAsync(encrypted, output, passphrase, cancellationToken);
        await output.FlushAsync(cancellationToken);
        throw fail();
    }
}
