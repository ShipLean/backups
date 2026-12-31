using System.Security.Cryptography;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

public sealed class FilesTests : SqliteEndToEndFixture
{
    private const string SecondPassphrase = "second passphrase of the notes app";
    private const string Voice = "2026/03/voice note é.m4a";

    [Test]
    public async Task Files_WhenReplacedAndDeletedBetweenRuns_ShouldMatchTheAppAfterRestore()
    {
        await using var app = await NotesApp.StartAsync(Root, Destination, NotesApp.PerFile);
        await AddFilesAsync(app);
        var first = await app.SucceedingBackUpAsync();
        first.FilesCopied.ShouldBe(4);
        first.DatabaseObjectKey!.ShouldEndWith(".tar.slbk");
        var before = await VersionsAsync(app);

        await app.Files.SaveAsync("photo.png", "image/webp", RandomNumberGenerator.GetBytes(900));
        await app.Files.DeleteAsync(Voice);
        await app.Files.SaveAsync("new/list.csv", "text/csv", RandomNumberGenerator.GetBytes(40));
        var second = await app.SucceedingBackUpAsync();
        var third = await app.SucceedingBackUpAsync();

        second.FilesCopied.ShouldBe(2);
        third.FilesCopied.ShouldBe(0);
        var after = await VersionsAsync(app);
        string.CompareOrdinal(before["photo.png"], after["photo.png"]).ShouldBeLessThan(0);
        DestinationObjects().Where(key => key.StartsWith("versioned/", StringComparison.Ordinal)).ShouldBe(
            [Copy(1, after, "empty.txt"), Copy(1, after, "new/list.csv"), Copy(1, after, "scan.pdf"), Copy(1, after, "photo.png")],
            ignoreOrder: true);
        var files = await app.FilesAsync();
        var listed = await app.Database.QueryAsync("SELECT key, version, content_type FROM files ORDER BY key");
        var download = Download("download");
        await app.LoseAsync();

        var store = new RestoredFiles(Folder("files"));
        var restored = await NotesApp.RunCliAsync(NotesSettings.FirstPassphrase, store, "restore-blobs", "--in", download);

        // What the command says about the archives under database/ is left to a test of its own.
        restored.Output.ShouldContain("Restored 4, skipped 0");
        restored.Error.ShouldNotContain("versioned");
        (await store.ContentsAsync()).ShouldBe(files);
        var unpacked = await NotesApp.UnpackAsync(Destination, third, Folder("unpacked"));
        var copy = new NotesDatabase(Path.Combine(unpacked, "database.sqlite"));
        (await copy.QueryAsync("SELECT key, version, content_type FROM files ORDER BY key")).ShouldBe(listed);
        copy.Close();
    }

    [Test]
    public async Task Files_WhenADeletedKeyIsSavedAgain_ShouldRestoreTheNewBytes()
    {
        await using var app = await NotesApp.StartAsync(Root, Destination, NotesApp.PerFile);
        await app.Files.SaveAsync("a.txt", "text/plain", RandomNumberGenerator.GetBytes(100));
        await app.SucceedingBackUpAsync();
        var old = await app.FilesAsync();

        await app.Files.DeleteAsync("a.txt");
        await app.Files.SaveAsync("a.txt", "text/plain", RandomNumberGenerator.GetBytes(100));
        var second = await app.SucceedingBackUpAsync();

        second.FilesCopied.ShouldBe(1);
        var files = await app.FilesAsync();
        files["a.txt"].ShouldNotBe(old["a.txt"]);
        var download = Download("download");
        await app.LoseAsync();
        var store = new RestoredFiles(Folder("files"));
        await NotesApp.RunCliAsync(NotesSettings.FirstPassphrase, store, "restore-blobs", "--in", download);
        (await store.ContentsAsync()).ShouldBe(files);
    }

    [Test]
    public async Task Files_WhenAnOlderDatabaseIsRestored_ShouldGetTheNewestVersion()
    {
        await using var app = await NotesApp.StartAsync(Root, Destination, NotesApp.PerFile);
        await AddFilesAsync(app);
        var first = await app.SucceedingBackUpAsync();
        var old = await app.FilesAsync();
        var versions = await VersionsAsync(app);

        await app.Files.SaveAsync("photo.png", "image/webp", RandomNumberGenerator.GetBytes(900));
        await app.Files.DeleteAsync(Voice);
        await app.SucceedingBackUpAsync();
        var newest = await app.FilesAsync();
        var download = Download("download");
        await app.LoseAsync();

        var unpacked = await NotesApp.UnpackAsync(Destination, first, Folder("unpacked"));
        var store = new RestoredFiles(Folder("files"));
        var restored = await NotesApp.RunCliAsync(NotesSettings.FirstPassphrase, store, "restore-blobs", "--in", download);

        restored.Output.ShouldContain("Restored 3, skipped 0");
        restored.Error.ShouldNotContain("versioned");
        var copy = new NotesDatabase(Path.Combine(unpacked, "database.sqlite"));
        (await copy.QueryAsync("SELECT key, printf('%019d', version), content_type FROM files WHERE key IN ('photo.png', $voice) ORDER BY key", ("$voice", Voice)))
            .ShouldBe([$"{Voice}|{versions[Voice]}|audio/mp4", $"photo.png|{versions["photo.png"]}|image/png"]);
        copy.Close();
        var contents = await store.ContentsAsync();
        contents.ShouldBe(newest);
        contents["photo.png"].ShouldNotBe(old["photo.png"]);
        contents.ShouldNotContainKey(Voice);
    }

    [TestCase(NotesSettings.FirstPassphrase, SecondPassphrase)]
    [TestCase(SecondPassphrase, NotesSettings.FirstPassphrase)]
    public async Task Files_WhenPassphraseChanged_ShouldRestoreWithOldAndNew(string one, string other)
    {
        await using var app = await NotesApp.StartAsync(Root, Destination, NotesApp.PerFile);
        await AddFilesAsync(app);
        var first = await app.SucceedingBackUpAsync();

        app.Settings.Save(Destination, SecondPassphrase, generation: 2);
        await app.Files.SaveAsync("photo.png", "image/webp", RandomNumberGenerator.GetBytes(900));
        await app.Files.DeleteAsync(Voice);
        await app.Files.SaveAsync("new/list.csv", "text/csv", RandomNumberGenerator.GetBytes(40));
        var second = await app.SucceedingBackUpAsync();

        // Unchanged files keep their only copy under the old passphrase.
        second.FilesCopied.ShouldBe(2);
        var versions = await VersionsAsync(app);
        DestinationObjects().Where(key => key.StartsWith("versioned/", StringComparison.Ordinal)).ShouldBe(
            [Copy(1, versions, "empty.txt"), Copy(1, versions, "scan.pdf"), Copy(2, versions, "new/list.csv"), Copy(2, versions, "photo.png")],
            ignoreOrder: true);
        var files = await app.FilesAsync();
        var download = Download("download");
        await app.LoseAsync();

        var store = new RestoredFiles(Folder("files"));
        var withOne = await NotesApp.RunCliAsync(one, store, "restore-blobs", "--in", download);
        var withOther = await NotesApp.RunCliAsync(other, store, "restore-blobs", "--in", download);

        // Each run fails on the other generation's files, as the usage text says.
        withOne.ExitCode.ShouldBe(1);
        withOne.Output.ShouldContain("Restored 2, skipped 0");
        withOther.ExitCode.ShouldBe(1);
        withOther.Output.ShouldContain("Restored 2, skipped 0");
        (await store.ContentsAsync()).ShouldBe(files);

        // Each database backup opens with the passphrase of its own run.
        await NotesApp.UnpackAsync(Destination, first, Folder("old-database"));
        var unpacked = await NotesApp.UnpackAsync(Destination, second, Folder("new-database"), SecondPassphrase);
        File.Exists(Path.Combine(unpacked, "database.sqlite")).ShouldBeTrue();
    }
}
