namespace ShipLean.Backups;

// ---------- C2 File format: SLBK1, unchanged from ShipLean.
public interface IBackupCipher
{
    Stream OpenEncryptor(Stream output, string passphrase);
    Task DecryptAsync(Stream encrypted, Stream output, string passphrase, CancellationToken cancellationToken);
}
