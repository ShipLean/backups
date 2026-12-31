using System.Formats.Tar;
using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// Back up, lose everything, restore.
[TestFixture]
public class BackupAndRestoreTests
{
    // backup_run is left out: the dump is taken during its own run, so it holds that run as Running and the source no longer does.
    private static readonly string[] Kept = ["project", "work_item", "attachment", "backup_settings", "project_items"];

    private ConsumerDatabase _app = null!;
    private DirectoryInfo _restore = null!;

    [SetUp]
    public async Task CreateApp()
    {
        _app = await ConsumerDatabase.CreateAsync();
        _restore = Directory.CreateTempSubdirectory("backups-e2e-restore-");
    }

    [TearDown]
    public async Task RemoveApp()
    {
        await _app.DisposeAsync();
        _restore.Delete(recursive: true);
    }

    private string Downloaded => Path.Combine(_restore.FullName, "downloaded");

    private string Restored => Path.Combine(_restore.FullName, "restored");

    // Retention goes by StartedAt, and a system clock can step back between two runs.
    private static Task<BackupRun> LaterBackupAsync(ConsumerApp app, FakeTimeProvider clock)
    {
        clock.Advance(TimeSpan.FromMinutes(1));
        return app.BackUpAsync();
    }

    [Test]
    public async Task Backup_WhenRestoredIntoANewServer_ShouldHoldTheSameRowsAndFiles()
    {
        var files = await _app.AddFilesAsync();
        BackupRun row;
        string log;
        await using (var app = await ConsumerApp.StartAsync(_app))
        {
            row = await app.BackUpAsync();
            log = app.Log.Text;
        }

        var before = await Restore.ContentAsync(_app.ConnectionString, Kept);
        row.State.ShouldBe(BackupRunState.Succeeded, log);
        row.FilesCopied.ShouldBe(4);
        row.FilesMissing.ShouldBe(0);
        log.ShouldContain(row.Id.ToString());
        log.ShouldNotContain(ConsumerDatabase.FirstPassphrase);
        log.ShouldNotContain(_app.Bucket.SecretKey!);

        var keys = await Restore.DownloadAsync(_app.Bucket, Downloaded);
        keys.Count.ShouldBe(5);
        var dump = Path.Combine(_restore.FullName, "database.dump");
        var decrypted = await Restore.CliAsync(
            ConsumerDatabase.FirstPassphrase, Restored, "decrypt-backup", "--in", Path.Combine(Downloaded, row.DatabaseObjectKey!), "--out", dump);
        decrypted.Exit.ShouldBe(0, decrypted.Error);
        var restored = await Restore.CliAsync(ConsumerDatabase.FirstPassphrase, Restored, "restore-blobs", "--in", Downloaded);
        restored.Exit.ShouldBe(0, restored.Error);
        var target = await Restore.DatabaseAsync(dump);

        new FolderStore(Restored).Contents().ShouldBe(files.Order(StringComparer.Ordinal));
        var after = await Restore.ContentAsync(target, Kept);
        after.ShouldBe(before);
        after.Count(line => line.StartsWith("work_item ", StringComparison.Ordinal)).ShouldBe(501);
        after.ShouldContain("sequence ticket_number 1014");
        // The rows the app left out: the table is there and empty, and the source's still has its row.
        (await Restore.ContentAsync(target, "session")).ShouldNotContain(line => line.StartsWith("session ", StringComparison.Ordinal));
        (await Restore.ContentAsync(_app.ConnectionString, "session")).ShouldContain(line => line.StartsWith("session ", StringComparison.Ordinal));
    }

    // Both orders of the two passphrases, with one file that changed between the generations.
    [TestCase(1, 2)]
    [TestCase(2, 1)]
    public async Task Backup_WhenPassphraseChanged_ShouldRestoreBothGenerations(int first, int second)
    {
        string[] passphrases = [ConsumerDatabase.FirstPassphrase, ConsumerDatabase.SecondPassphrase];
        var same = await _app.AddFileAsync("attachments/same", "text/plain", "never changes"u8.ToArray());
        await _app.AddFileAsync("attachments/changes", "text/plain", "old"u8.ToArray());
        await using var app = await ConsumerApp.StartAsync(_app);
        var one = await app.BackUpAsync();
        var changes = await _app.WriteFileAsync("attachments/changes", "text/plain", "newer"u8.ToArray());
        await _app.ExecuteAsync("INSERT INTO project (name, created_at) VALUES ('after the change', now())");
        await _app.SaveSettingsAsync(ConsumerDatabase.SecondPassphrase, generation: 2);
        var two = await app.BackUpAsync();

        (one.State, two.State).ShouldBe((BackupRunState.Succeeded, BackupRunState.Succeeded), app.Log.Text);
        (one.PassphraseGeneration, two.PassphraseGeneration, two.FilesCopied).ShouldBe((1, 2, 2));

        await Restore.DownloadAsync(_app.Bucket, Downloaded);
        var runs = new List<(int Exit, string Error)>();
        foreach (var generation in new[] { first, second })
        {
            runs.Add(await Restore.CliAsync(passphrases[generation - 1], Restored, "restore-blobs", "--in", Downloaded));
        }

        // The other generation's files count as failed in each run.
        runs.ShouldAllBe(r => r.Exit == 1, string.Join(Environment.NewLine, runs));
        new FolderStore(Restored).Contents().ShouldBe(new[] { same, changes }.Order(StringComparer.Ordinal), ignoreOrder: false, string.Join(Environment.NewLine, runs));
        foreach (var (row, projects) in new[] { (one, 2), (two, 3) })
        {
            var dump = Path.Combine(_restore.FullName, $"g{row.PassphraseGeneration}.dump");
            var decrypted = await Restore.CliAsync(
                passphrases[row.PassphraseGeneration - 1], Restored, "decrypt-backup", "--in", Path.Combine(Downloaded, row.DatabaseObjectKey!), "--out", dump);
            decrypted.Exit.ShouldBe(0, decrypted.Error);
            var content = await Restore.ContentAsync(await Restore.DatabaseAsync(dump), "project");
            content.Count(line => line.StartsWith("project ", StringComparison.Ordinal)).ShouldBe(projects);
        }
    }

    [Test]
    public async Task Backup_WhenKeepCountReached_ShouldHoldThatManyDumps()
    {
        await _app.AddFileAsync("attachments/kept", "text/plain", "kept"u8.ToArray());
        await _app.AddFileAsync("attachments/dropped", "text/plain", "dropped"u8.ToArray());
        await _app.SaveSettingsAsync(keep: 3);
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        await using var app = await ConsumerApp.StartAsync(_app, clock: clock);
        var runs = new List<BackupRun>();
        for (var i = 0; i < 5; i++)
        {
            runs.Add(await LaterBackupAsync(app, clock));
            if (i == 1)
            {
                (await Restore.KeysAsync(_app.Bucket)).ShouldContain("backups/e2e/attachments/g1/attachments/dropped.slbk");
                await _app.ExecuteAsync("UPDATE attachment SET deleted = true WHERE key = 'attachments/dropped'");
            }
        }

        runs.ShouldAllBe(r => r.State == BackupRunState.Succeeded, app.Log.Text);
        var keys = await Restore.KeysAsync(_app.Bucket);
        keys.Where(key => key.StartsWith("backups/e2e/database/", StringComparison.Ordinal))
            .ShouldBe(runs.Skip(2).Select(r => r.DatabaseObjectKey!).Order(StringComparer.Ordinal), app.Log.Text);
        keys.Where(key => key.StartsWith("backups/e2e/attachments/", StringComparison.Ordinal))
            .ShouldBe(["backups/e2e/attachments/g1/attachments/kept.slbk"]);
        var rows = await app.Store.RecentAsync(100, CancellationToken.None);
        rows.Where(r => r.PrunedAt is not null).Select(r => r.Id).ShouldBe(runs.Take(2).Select(r => r.Id), ignoreOrder: true);
    }

    [Test]
    public async Task Files_WhenCopyingFailsTwice_ShouldStillRestoreTheLastCompleteBackup()
    {
        var file = await _app.AddFileAsync("attachments/first", "image/png", RandomNumberGenerator.GetBytes(1000));
        await _app.SaveSettingsAsync(keep: 1);
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        await using var app = await ConsumerApp.StartAsync(_app, clock: clock);
        var complete = await app.BackUpAsync();
        var before = await Restore.ContentAsync(_app.ConnectionString, "project", "work_item");

        // A row whose file is gone: the source can't open it, so every copy from now on fails.
        await _app.ExecuteAsync("INSERT INTO attachment (key, content_type) VALUES ('attachments/lost', 'text/plain')");
        var second = await LaterBackupAsync(app, clock);
        var third = await LaterBackupAsync(app, clock);

        complete.State.ShouldBe(BackupRunState.Succeeded, app.Log.Text);
        (second.State, third.State).ShouldBe((BackupRunState.Failed, BackupRunState.Failed), app.Log.Text);
        third.Error.ShouldNotBeNull().ShouldContain("attachments/lost");
        third.DatabaseObjectKey.ShouldNotBeNull();
        (await Restore.DownloadAsync(_app.Bucket, Downloaded))
            .Where(key => key.StartsWith("backups/e2e/database/", StringComparison.Ordinal))
            .ShouldBe(new[] { complete.DatabaseObjectKey!, third.DatabaseObjectKey }.Order(StringComparer.Ordinal), app.Log.Text);
        var dump = Path.Combine(_restore.FullName, "database.dump");
        var decrypted = await Restore.CliAsync(
            ConsumerDatabase.FirstPassphrase, Restored, "decrypt-backup", "--in", Path.Combine(Downloaded, complete.DatabaseObjectKey!), "--out", dump);
        decrypted.Exit.ShouldBe(0, decrypted.Error);
        var restored = await Restore.CliAsync(ConsumerDatabase.FirstPassphrase, Restored, "restore-blobs", "--in", Downloaded);
        restored.Exit.ShouldBe(0, restored.Error);
        new FolderStore(Restored).Contents().ShouldBe([file]);
        (await Restore.ContentAsync(await Restore.DatabaseAsync(dump), "project", "work_item")).ShouldBe(before);
    }

    // An app with a key folder as well: the database and the folder travel in one archive, the files one by one.
    [Test]
    public async Task Backup_WhenTheAppHasAKeyFolder_ShouldRestoreItWithTheDatabaseAndTheFiles()
    {
        var file = await _app.AddFileAsync("attachments/note", "text/markdown", "# note"u8.ToArray());
        var keys = Directory.CreateDirectory(Path.Combine(_app.Folder.FullName, "keys", "old"));
        var ring = RandomNumberGenerator.GetBytes(4000);
        await File.WriteAllBytesAsync(Path.Combine(keys.Parent!.FullName, "ring.xml"), ring);
        await File.WriteAllTextAsync(Path.Combine(keys.FullName, "clé 1.xml"), "<key/>");
        BackupRun row;
        await using (var app = await ConsumerApp.StartAsync<PostgresRunStore>(
            _app, AppRuns.InProcess, null,
            backups => backups.AddFolder(_ => new BackupFolder("keys", keys.Parent.FullName))))
        {
            row = await app.BackUpAsync();
            row.State.ShouldBe(BackupRunState.Succeeded, app.Log.Text);
        }

        row.DatabaseObjectKey.ShouldNotBeNull().ShouldEndWith(".tar.slbk");
        await Restore.DownloadAsync(_app.Bucket, Downloaded);
        var tar = Path.Combine(_restore.FullName, "backup.tar");
        var decrypted = await Restore.CliAsync(
            ConsumerDatabase.FirstPassphrase, Restored, "decrypt-backup", "--in", Path.Combine(Downloaded, row.DatabaseObjectKey), "--out", tar);
        decrypted.Exit.ShouldBe(0, decrypted.Error);
        var unpacked = Directory.CreateDirectory(Path.Combine(_restore.FullName, "unpacked")).FullName;
        await TarFile.ExtractToDirectoryAsync(tar, unpacked, overwriteFiles: false);
        (await File.ReadAllBytesAsync(Path.Combine(unpacked, "folders", "keys", "ring.xml"))).ShouldBe(ring);
        (await File.ReadAllTextAsync(Path.Combine(unpacked, "folders", "keys", "old", "clé 1.xml"))).ShouldBe("<key/>");
        var target = await Restore.DatabaseAsync(Path.Combine(unpacked, "database.dump"));
        (await Restore.ContentAsync(target, Kept)).ShouldBe(await Restore.ContentAsync(_app.ConnectionString, Kept));
        var restored = await Restore.CliAsync(
            ConsumerDatabase.FirstPassphrase, Restored, "restore-blobs", "--in", Path.Combine(Downloaded, "backups", "e2e", "attachments"));
        restored.Exit.ShouldBe(0, restored.Error);
        new FolderStore(Restored).Contents().ShouldBe([file]);
    }
}
