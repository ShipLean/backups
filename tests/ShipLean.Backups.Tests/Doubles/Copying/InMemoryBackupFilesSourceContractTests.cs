using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Doubles.Copying;

// With and without versions, and as a source whose files are never deleted.
[TestFixture(true, true)]
[TestFixture(false, true)]
[TestFixture(false, false)]
public class InMemoryBackupFilesSourceContractTests(bool versioned, bool deletes) : BackupFileSourceContract
{
    private InMemoryBackupFiles _files = null!;

    protected override IBackupFileSource Source => _files;

    protected override bool HasVersions => versioned;

    protected override bool HasDeletes => deletes;

    [SetUp]
    public void CreateFiles() => _files = new InMemoryBackupFiles(new BackupFileRules(FileCopyMode.OneObjectPerFile, versioned));

    protected override Task AddAsync(string key, Stream content, string contentType) =>
        _files.PutAsync(key, content, contentType, CancellationToken.None);

    protected override Task ReplaceAsync(string key, Stream content, string contentType) =>
        _files.PutAsync(key, content, contentType, CancellationToken.None);

    protected override Task DeleteAsync(string key)
    {
        _files.Delete(key);
        return Task.CompletedTask;
    }
}
