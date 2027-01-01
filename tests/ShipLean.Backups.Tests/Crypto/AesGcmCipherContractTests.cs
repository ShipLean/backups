using ShipLean.Backups.Crypto;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Crypto;

[TestFixture]
public class AesGcmCipherContractTests : BackupCipherContract
{
    protected override IBackupCipher Create() => new AesGcmBackupCipher(CipherTestOptions.ShipLean);
}
