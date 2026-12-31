using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Doubles.Copying;

public class InMemoryBackupFilesTests
{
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
