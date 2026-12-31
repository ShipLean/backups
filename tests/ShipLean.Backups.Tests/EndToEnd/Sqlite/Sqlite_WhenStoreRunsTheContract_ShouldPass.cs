using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// The package's contract for a run store, run against the app's store over its own SQLite database.
public sealed class Sqlite_WhenStoreRunsTheContract_ShouldPass : BackupRunStoreContract
{
    private const string Count = "SELECT COUNT(*) FROM backup_runs";

    private readonly List<NotesDatabase> _databases = [];
    private readonly List<string> _folders = [];

    [OneTimeSetUp]
    public void LoadSqlite() => SQLitePCL.Batteries_V2.Init();

    [TearDown]
    public void DeleteDatabases()
    {
        _databases.ForEach(database => database.Close());
        _folders.ForEach(folder => Directory.Delete(folder, recursive: true));
        _databases.Clear();
        _folders.Clear();
    }

    protected override async Task<IBackupRunStore> CreateAsync()
    {
        var folder = Directory.CreateTempSubdirectory("backups-e2e-store-").FullName;
        _folders.Add(folder);
        var database = new NotesDatabase(Path.Combine(folder, NotesDatabase.FileName));
        _databases.Add(database);
        await database.CreateAsync();
        return new NotesRunStore(database);
    }

    protected override async Task<int> CountRowsAsync(IBackupRunStore store) =>
        int.Parse((await _databases[^1].QueryAsync(Count)).Single(), System.Globalization.CultureInfo.InvariantCulture);

    protected override Task<IBackupRunStore> OpenAnotherAsync(IBackupRunStore store) =>
        Task.FromResult<IBackupRunStore>(new NotesRunStore(_databases[^1]));
}
