using System.Text;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

public sealed class ArchiveTests : SqliteEndToEndFixture
{
    private const string Secret = "api key of the mail provider";

    [Test]
    public async Task Archive_WhenRestored_ShouldHoldDatabaseKeysAndFiles()
    {
        await using var app = await NotesApp.StartAsync(Root, Destination, NotesApp.InArchive);
        await app.Database.ExecuteAsync("INSERT INTO notes (body) VALUES ('first'), ('zweite Notiz é'), ($secret)", ("$secret", app.Protect(Secret)));
        await AddFilesAsync(app);
        var notes = await app.Database.QueryAsync("SELECT id, body FROM notes ORDER BY id");
        var listed = await app.Database.QueryAsync("SELECT key, version, content_type FROM files ORDER BY key");
        var files = await app.FilesAsync();

        var run = await app.SucceedingBackUpAsync();

        DestinationObjects().ShouldBe([run.DatabaseObjectKey!]);
        run.DatabaseObjectKey.ShouldEndWith(".tar.slbk");
        run.FilesCopied.ShouldBe(files.Count);
        run.FilesBytes.ShouldBe(2000 + 70_000 + (3 * 1024 * 1024));
        Directory.EnumerateFileSystemEntries(app.TempFolder).ShouldBeEmpty();
        await app.LoseAsync();

        // The database and the key folder come from decrypt-backup, the files from restore-blobs on the object itself.
        var unpacked = await NotesApp.UnpackAsync(Destination, run, Folder("unpacked"));
        var disk = new NotesFolders(Path.Combine(Folder("new-host"), "data"));
        Directory.CreateDirectory(disk.Keys);
        Directory.CreateDirectory(disk.Files);
        File.Copy(Path.Combine(unpacked, "database.sqlite"), disk.Database);
        foreach (var key in Directory.EnumerateFiles(Path.Combine(unpacked, "folders", "keys")))
        {
            File.Copy(key, Path.Combine(disk.Keys, Path.GetFileName(key)));
        }

        var store = new RestoredFiles(disk.Files);
        var restored = await NotesApp.RunCliAsync(
            NotesSettings.FirstPassphrase, store, "restore-blobs", "--in", Path.Combine(Destination, run.DatabaseObjectKey));

        restored.Error.ShouldBeEmpty();
        restored.ExitCode.ShouldBe(0);
        restored.Output.ShouldContain($"Restored {files.Count}, skipped 0");
        (await store.ContentsAsync()).ShouldBe(files);

        await using var again = await NotesApp.StartAsync(Folder("new-host"), Destination, NotesApp.InArchive);
        (await again.Database.QueryAsync("SELECT id, body FROM notes ORDER BY id")).ShouldBe(notes);
        (await again.Database.QueryAsync("SELECT key, version, content_type FROM files ORDER BY key")).ShouldBe(listed);
        (await again.FilesAsync()).ShouldBe(files);
        var protectedSecret = (await again.Database.QueryAsync("SELECT body FROM notes WHERE id = 3")).Single();
        again.Unprotect(protectedSecret).ShouldBe(Secret);

        // The copy was made during the run, so its row says Running. The restored app closes it and backs up again.
        var next = await again.SucceedingBackUpAsync();
        var copied = (await again.Service<IBackupRunStore>().RecentAsync(10, default)).Single(row => row.Id == run.Id);
        copied.State.ShouldBe(BackupRunState.Failed);
        next.FilesCopied.ShouldBe(files.Count);
    }

    [TestCase("wal")]
    [TestCase("delete")]
    public async Task Archive_WhenAWriterIsBusy_ShouldStillBeConsistent(string journalMode)
    {
        await using var app = await NotesApp.StartAsync(Root, Destination, NotesApp.InArchive);
        (await app.Database.QueryAsync(journalMode == "wal" ? "PRAGMA journal_mode = wal" : "PRAGMA journal_mode = delete"))
            .ShouldBe([journalMode]);
        // Large enough that the copy takes a while. Every transaction adds one row to each of two tables far apart in the file.
        await app.Database.ExecuteAsync("CREATE TABLE debits (id INTEGER PRIMARY KEY, amount INTEGER NOT NULL)");
        await app.Database.ExecuteAsync("CREATE TABLE ballast (bytes BLOB NOT NULL)");
        await app.Database.ExecuteAsync(
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 8000) INSERT INTO ballast SELECT randomblob(2000) FROM n");
        await app.Database.ExecuteAsync("CREATE TABLE credits (id INTEGER PRIMARY KEY, amount INTEGER NOT NULL)");

        var committed = 0;
        var underWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        // Some twenty commits a second. With a shorter pause a rollback journal can keep every other writer of the file,
        // the run log included, waiting past its busy timeout.
        var writer = Task.Run(async () =>
        {
            using var pace = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            while (!stop.IsCancellationRequested && await pace.WaitForNextTickAsync())
            {
                await app.Database.ExecuteAsync(
                    "BEGIN IMMEDIATE; INSERT INTO debits (amount) VALUES (1); INSERT INTO credits (amount) VALUES (1); COMMIT");
                if (Interlocked.Increment(ref committed) == 20)
                {
                    underWay.SetResult();
                }
            }
        });
        await using var timeout = limit.Token.Register(() => underWay.TrySetCanceled());
        await underWay.Task;

        var before = Volatile.Read(ref committed);
        var run = await app.SucceedingBackUpAsync();
        var after = Volatile.Read(ref committed);
        await stop.CancelAsync();
        await writer;

        var unpacked = await NotesApp.UnpackAsync(Destination, run, Folder("unpacked"));
        var copy = new NotesDatabase(Path.Combine(unpacked, "database.sqlite"));
        (await copy.QueryAsync("PRAGMA integrity_check")).ShouldBe(["ok"]);
        var debits = long.Parse((await copy.QueryAsync("SELECT COUNT(*) FROM debits")).Single(), System.Globalization.CultureInfo.InvariantCulture);
        var credits = long.Parse((await copy.QueryAsync("SELECT COUNT(*) FROM credits")).Single(), System.Globalization.CultureInfo.InvariantCulture);
        copy.Close();
        await TestContext.Out.WriteLineAsync($"{journalMode}: {before} before, {debits} in the copy, {after} after");
        credits.ShouldBe(debits);
        debits.ShouldBeGreaterThanOrEqualTo(before);
        debits.ShouldBeLessThanOrEqualTo(committed);
        after.ShouldBeGreaterThan(before);
    }

    [Test]
    public async Task Archive_WhenRowsLeftOut_ShouldNotHoldThem()
    {
        const string token = "session-token-7f3a9c1e5b";
        const string body = "note-that-stays-4d2b8e6a";
        await using var app = await NotesApp.StartAsync(Root, Destination, NotesApp.InArchive);
        await app.Database.ExecuteAsync("INSERT INTO notes (body) VALUES ($body)", ("$body", body));
        await app.Database.ExecuteAsync("INSERT INTO sessions (token) VALUES ($token), ($token || '-second')", ("$token", token));

        var run = await app.SucceedingBackUpAsync();

        var unpacked = await NotesApp.UnpackAsync(Destination, run, Folder("unpacked"));
        var tar = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(Path.Combine(Root, "unpacked", "backup.tar")));
        tar.ShouldContain(body);
        tar.ShouldNotContain(token);
        var copy = new NotesDatabase(Path.Combine(unpacked, "database.sqlite"));
        (await copy.QueryAsync("SELECT COUNT(*) FROM sessions")).ShouldBe(["0"]);
        (await copy.QueryAsync("SELECT body FROM notes")).ShouldBe([body]);
        copy.Close();
        (await app.Database.QueryAsync("SELECT COUNT(*) FROM sessions")).ShouldBe(["2"]);
    }
}
