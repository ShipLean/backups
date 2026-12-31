using ShipLean.Backups.Locking;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Locking;

public class InProcessBackupLockContractTests : BackupLockContract
{
    protected override Task<IBackupLock> CreateAsync() => Task.FromResult<IBackupLock>(new InProcessBackupLock());
}
