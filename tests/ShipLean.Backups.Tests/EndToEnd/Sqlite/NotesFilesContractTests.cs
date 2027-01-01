using Microsoft.Extensions.Time.Testing;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// The package's contract for a file source, run against the app's, with the rules of both setups. The clock stands still,
// so every save of a test falls on the same tick.
[TestFixture(true)]
[TestFixture(false)]
public sealed class NotesFilesContractTests(bool versioned) : BackupFileSourceContract
{
    private string _root = "";
    private NotesDatabase _database = null!;
    private NotesFiles _files = null!;

    protected override IBackupFileSource Source => _files;

    protected override bool HasVersions => versioned;

    [OneTimeSetUp]
    public void LoadSqlite() => SQLitePCL.Batteries_V2.Init();

    [SetUp]
    public async Task CreateFiles()
    {
        _root = Directory.CreateTempSubdirectory("backups-e2e-files-").FullName;
        var folders = new NotesFolders(_root);
        Directory.CreateDirectory(folders.Files);
        _database = new NotesDatabase(folders.Database);
        await _database.CreateAsync();
        _files = new NotesFiles(_database, folders, versioned ? NotesApp.PerFile : NotesApp.InArchive, new FakeTimeProvider());
    }

    [TearDown]
    public void DeleteFiles()
    {
        _database.Close();
        Directory.Delete(_root, recursive: true);
    }

    protected override Task AddAsync(string key, Stream content, string contentType) => _files.SaveAsync(key, contentType, content);

    protected override Task ReplaceAsync(string key, Stream content, string contentType) => _files.SaveAsync(key, contentType, content);

    protected override Task DeleteAsync(string key) => _files.DeleteAsync(key);
}
