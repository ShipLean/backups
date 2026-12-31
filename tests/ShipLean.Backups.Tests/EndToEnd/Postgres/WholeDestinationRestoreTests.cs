namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// An app with a key folder and files one by one keeps its runs as archives beside the file copies.
[TestFixture]
public class WholeDestinationRestoreTests
{
    [Test]
    public async Task Restore_WhenTheWholeDestinationHoldsARunArchive_ShouldRestoreTheFilesAndExitCleanly()
    {
        await using var database = await ConsumerDatabase.CreateAsync();
        var file = await database.AddFileAsync("attachments/note", "text/plain", "note"u8.ToArray());
        var keys = Directory.CreateDirectory(Path.Combine(database.Folder.FullName, "keys"));
        await File.WriteAllTextAsync(Path.Combine(keys.FullName, "ring.xml"), "<key/>");
        await using (var app = await ConsumerApp.StartAsync<PostgresRunStore>(
            database, AppRuns.InProcess, null, backups => backups.AddFolder(_ => new BackupFolder("keys", keys.FullName))))
        {
            (await app.BackUpAsync()).State.ShouldBe(BackupRunState.Succeeded, app.Log.Text);
        }

        var downloaded = Path.Combine(database.Folder.FullName, "downloaded");
        var store = Path.Combine(database.Folder.FullName, "restored");
        await Restore.DownloadAsync(database.Bucket, downloaded);

        var restored = await Restore.CliAsync(ConsumerDatabase.FirstPassphrase, store, "restore-blobs", "--in", downloaded);

        new FolderStore(store).Contents().ShouldBe([file]);
        restored.Exit.ShouldBe(0, restored.Error);
    }
}
