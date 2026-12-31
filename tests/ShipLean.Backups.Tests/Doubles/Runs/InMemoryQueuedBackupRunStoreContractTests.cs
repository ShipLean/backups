using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Doubles.Runs;

public class InMemoryQueuedBackupRunStoreContractTests : QueuedBackupRunStoreContract
{
    protected override Task<IBackupRunStore> CreateAsync() => Task.FromResult<IBackupRunStore>(new InMemoryBackupRunStore());

    protected override Task<int> CountRowsAsync(IBackupRunStore store) => Task.FromResult(((InMemoryBackupRunStore)store).Rows.Count);
}
