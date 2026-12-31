using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Doubles.Runs;

public class InMemoryBackupLockContractTests : LosableBackupLockContract
{
    protected override Task<IBackupLock> CreateAsync() => Task.FromResult<IBackupLock>(new InMemoryBackupLock());

    protected override Task LoseAsync(IBackupLock backupLock, IBackupLease lease)
    {
        ((InMemoryBackupLock)backupLock).Lose();
        return Task.CompletedTask;
    }
}
