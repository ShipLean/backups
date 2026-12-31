using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Doubles.Runs;

// The contract also holds for a store that drops FilesMissing.
public class StoreWithoutFilesMissingContractTests : BackupRunStoreContract
{
    protected override bool KeepsFilesMissing => false;

    protected override Task<IBackupRunStore> CreateAsync() => Task.FromResult<IBackupRunStore>(new StoreWithoutFilesMissing());

    protected override Task<int> CountRowsAsync(IBackupRunStore store) => Task.FromResult(((StoreWithoutFilesMissing)store).Inner.Rows.Count);
}
