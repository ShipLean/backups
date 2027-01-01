using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Doubles.Copying;

public class PassThroughCipherContractTests : BackupCipherContract
{
    protected override IBackupCipher Create() => new PassThroughBackupCipher();
}
