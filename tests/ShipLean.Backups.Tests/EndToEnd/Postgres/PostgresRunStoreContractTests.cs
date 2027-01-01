using Npgsql;
using ShipLean.Backups.Testing.Runs;
using ShipLean.Backups.Tests.Support;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// The run store of the app in these tests, against the package's contract.
[TestFixture]
public class Postgres_WhenStoreRunsTheContract_ShouldPass : QueuedBackupRunStoreContract
{
    private readonly Dictionary<IBackupRunStore, NpgsqlDataSource> _databases = [];

    [TearDown]
    public async Task CloseDatabases()
    {
        foreach (var database in _databases.Values.Distinct())
        {
            await database.DisposeAsync();
        }

        _databases.Clear();
    }

    protected override async Task<IBackupRunStore> CreateAsync()
    {
        var database = NpgsqlDataSource.Create(await TestServers.NewDatabaseAsync());
        await using (var schema = database.CreateCommand(PostgresRunStore.Schema))
        {
            await schema.ExecuteNonQueryAsync();
        }

        return Open(database);
    }

    protected override async Task<int> CountRowsAsync(IBackupRunStore store)
    {
        await using var command = _databases[store].CreateCommand("SELECT count(*)::int FROM backup_run");
        return (int)(await command.ExecuteScalarAsync())!;
    }

    protected override Task<IBackupRunStore> OpenAnotherAsync(IBackupRunStore store) => Task.FromResult(Open(_databases[store]));

    private IBackupRunStore Open(NpgsqlDataSource database)
    {
        var store = new PostgresRunStore(database);
        _databases.Add(store, database);
        return store;
    }
}
