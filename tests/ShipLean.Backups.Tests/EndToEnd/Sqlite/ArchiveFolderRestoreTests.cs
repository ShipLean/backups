using System.Security.Cryptography;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// An app with a key folder and one object for each file: every run also writes a .tar.slbk under database/, which holds
// the database and the keys but no file.
public sealed class ArchiveFolderRestoreTests : SqliteEndToEndFixture
{
    [Test]
    public async Task Restore_WhenTheDownloadHoldsArchivesWithoutFiles_ShouldSucceed()
    {
        await using var app = await NotesApp.StartAsync(Root, Destination, NotesApp.PerFile);
        await AddFilesAsync(app);
        await app.SucceedingBackUpAsync();
        var files = await app.FilesAsync();
        var download = Download("download");
        await app.LoseAsync();

        var store = new RestoredFiles(Folder("files"));
        var restored = await NotesApp.RunCliAsync(NotesSettings.FirstPassphrase, store, "restore-blobs", "--in", download);

        (await store.ContentsAsync()).ShouldBe(files);
        restored.Error.ShouldBeEmpty();
        restored.ExitCode.ShouldBe(0);
    }
}
