using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Doubles.Copying;

public class InMemoryBackupFilesTests
{
    [Test]
    public async Task Put_WhenTheKeyWasDeleted_ShouldNameItInBothLists()
    {
        var files = new InMemoryBackupFiles(new BackupFileRules(FileCopyMode.OneObjectPerFile));
        await files.PutAsync("a", new MemoryStream([1]), "text/plain", CancellationToken.None);
        files.Delete("a");

        await files.PutAsync("a", new MemoryStream([2]), "text/plain", CancellationToken.None);

        var listed = new List<string>();
        await foreach (var file in files.ListAsync(CancellationToken.None))
        {
            listed.Add(file.Key);
        }

        var deleted = new List<string>();
        await foreach (var key in files.ListDeletedAsync(CancellationToken.None))
        {
            deleted.Add(key);
        }

        listed.ShouldBe(["a"]);
        deleted.ShouldBe(["a"]);
    }

    [Test]
    public async Task MakeUnreadable_WhenOpened_ShouldGiveNothingButKeepTheKey()
    {
        var files = new InMemoryBackupFiles(new BackupFileRules(FileCopyMode.OneObjectPerFile));
        await files.PutAsync("a", new MemoryStream([1]), "text/plain", CancellationToken.None);

        files.MakeUnreadable("a");

        (await files.OpenAsync("a", CancellationToken.None)).ShouldBeNull();
        (await files.ExistsAsync("a", CancellationToken.None)).ShouldBeTrue();
    }
}
