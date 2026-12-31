using ShipLean.Backups.Locking;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Locking;

public class PostgresBackupLockContractTests : LosableBackupLockContract
{
    private LockDatabase _database = null!;

    protected override async Task<IBackupLock> CreateAsync()
    {
        _database = await LockDatabase.CreateAsync();
        return Instance();
    }

    // Another instance of the app, with the same database.
    protected override Task<IBackupLock> OpenAnotherAsync(IBackupLock backupLock) => Task.FromResult<IBackupLock>(Instance());

    protected override Task LoseAsync(IBackupLock backupLock, IBackupLease lease) => _database.TerminateHolderAsync();

    private PostgresBackupLock Instance()
    {
        var connectionString = _database.ConnectionString;
        return new PostgresBackupLock(() => connectionString, TimeProvider.System);
    }
}
