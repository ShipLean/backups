namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

public sealed class FolderTests : SqliteEndToEndFixture
{
    [Test]
    public async Task Folder_WhenUnmounted_ShouldFailTheRunAndCreateNothing()
    {
        var drive = Path.Combine(Root, "drive");
        await using var app = await NotesApp.StartAsync(Root, drive, NotesApp.PerFile);
        await AddFilesAsync(app);

        // Not there at all.
        var missing = await app.BackUpAsync();

        missing.State.ShouldBe(BackupRunState.Failed);
        missing.Error!.ShouldContain("folder");
        Directory.Exists(drive).ShouldBeFalse();

        Directory.CreateDirectory(drive);
        await app.SucceedingBackUpAsync();
        Directory.EnumerateFileSystemEntries(drive).ShouldNotBeEmpty();

        // The mount point is there and empty, as when the network drive is away.
        Directory.Delete(drive, recursive: true);
        Directory.CreateDirectory(drive);
        var empty = await app.BackUpAsync();

        empty.State.ShouldBe(BackupRunState.Failed);
        empty.Error!.ShouldContain("may not be mounted");
        Directory.EnumerateFileSystemEntries(drive).ShouldBeEmpty();

        // Gone again after it was in use.
        Directory.Delete(drive);
        var gone = await app.BackUpAsync();

        gone.State.ShouldBe(BackupRunState.Failed);
        Directory.Exists(drive).ShouldBeFalse();
        Directory.EnumerateFileSystemEntries(app.TempFolder).ShouldBeEmpty();

        // Saving the settings again accepts an empty folder, and everything is copied anew.
        Directory.CreateDirectory(drive);
        app.Settings.Save(drive);
        var accepted = await app.SucceedingBackUpAsync();

        accepted.FilesCopied.ShouldBe(4);
        File.Exists(Path.Combine(drive, accepted.DatabaseObjectKey!)).ShouldBeTrue();
    }
}
