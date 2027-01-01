using System.Diagnostics;
using System.Formats.Tar;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Configuration;
using ShipLean.Backups.Cli;
using ShipLean.Backups.Crypto;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Cli;

// The decrypt-backup and restore-blobs verbs, with the pass-through cipher.
[TestFixture]
public class BackupCliTests
{
    private const string Passphrase = "correct horse battery staple";
    private const string OtherPassphrase = "wrong horse battery staple";
    private const string PassphraseKey = "SHIPLEAN_BACKUP_PASSPHRASE";

    private static readonly BackupsOptions Options = new("shiplean", "ShipLean", "SHIPLEAN_BACKUP_") { FilesName = "attachments" };

    private readonly PassThroughBackupCipher _cipher = new();
    private string _dir = null!;
    private string _temp = null!;
    private InMemoryBackupFiles _store = null!;

    [SetUp]
    public void CreateFolders()
    {
        _dir = Directory.CreateTempSubdirectory("backups-cli-test-").FullName;
        _temp = Directory.CreateDirectory(Path.Combine(_dir, "temp")).FullName;
        _store = new InMemoryBackupFiles(new BackupFileRules(FileCopyMode.OneObjectPerFile));
    }

    [TearDown]
    public void DeleteFolders() => Directory.Delete(_dir, recursive: true);

    [Test]
    public async Task Decrypt_WhenFile_ShouldWriteDump()
    {
        var source = Encrypted("in/db.dump.slbk", Plain(1000), Passphrase);
        var target = Path.Combine(_dir, "out.dump");

        var run = await RunAsync(["decrypt-backup", "--in", source, "--out", target]);

        run.Exit.ShouldBe(0);
        (await File.ReadAllBytesAsync(target)).ShouldBe(Plain(1000));
        File.Exists(target + ".partial").ShouldBeFalse();
    }

    [Test]
    public async Task Decrypt_WhenFolder_ShouldDecryptAllAndStripSuffix()
    {
        Encrypted("in/database/a.dump.slbk", Plain(10), Passphrase);
        Encrypted("in/attachments/g1/deep/b.slbk", Plain(20), Passphrase);
        var target = Path.Combine(_dir, "out");

        var run = await RunAsync(["decrypt-backup", "--in", Path.Combine(_dir, "in"), "--out", target]);

        run.Exit.ShouldBe(0);
        (await File.ReadAllBytesAsync(Path.Combine(target, "database", "a.dump"))).ShouldBe(Plain(10));
        (await File.ReadAllBytesAsync(Path.Combine(target, "attachments", "g1", "deep", "b"))).ShouldBe(Plain(20));
    }

    [Test]
    public async Task Decrypt_WhenWrongPassphrase_ShouldExitOneWithoutEchoingIt()
    {
        var source = Encrypted("in/db.slbk", Plain(10), Passphrase);

        var run = await RunAsync(["decrypt-backup", "--in", source, "--out", Path.Combine(_dir, "out")], OtherPassphrase);

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain(source);
        run.Error.ShouldContain("run again with another --out");
        (run.Output + run.Error).ShouldNotContain(OtherPassphrase);
    }

    [Test]
    public async Task Decrypt_WhenFails_ShouldLeaveNoOutputFile()
    {
        // The plaintext has reached the partial file when the failure comes.
        var source = Encrypted("in/db.slbk", Plain(1000), Passphrase);
        var target = Path.Combine(_dir, "out");
        var seen = false;
        var cipher = new FailingAfterWriteCipher(() =>
        {
            seen = new FileInfo(target + ".partial") is { Exists: true, Length: 1000 };
            return new BackupDecryptException("cut short");
        });

        var run = await RunAsync(["decrypt-backup", "--in", source, "--out", target], cipher: cipher);

        run.Exit.ShouldBe(1);
        seen.ShouldBeTrue();
        File.Exists(target).ShouldBeFalse();
        File.Exists(target + ".partial").ShouldBeFalse();
    }

    [Test]
    public async Task Decrypt_WhenStopped_ShouldExitOneAndLeaveNoPartialFile()
    {
        var source = Encrypted("in/db.slbk", Plain(1000), Passphrase);
        var target = Path.Combine(_dir, "out");
        using var stop = new CancellationTokenSource();
        var cipher = new FailingAfterWriteCipher(() =>
        {
            stop.Cancel();
            return new OperationCanceledException(stop.Token);
        });

        var run = await RunAsync(["decrypt-backup", "--in", source, "--out", target], cipher: cipher, cancellationToken: stop.Token);

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain("Stopped before the end");
        Directory.GetFiles(_dir).ShouldBeEmpty();
    }

    [Test]
    public async Task Decrypt_WhenPassphraseOnStdin_ShouldDecrypt()
    {
        var source = Encrypted("in/db.slbk", Plain(100), Passphrase);
        var target = Path.Combine(_dir, "out");

        var run = await RunAsync(["decrypt-backup", "--in", source, "--out", target], null, input: new StringReader(Passphrase + "\n"));

        run.Exit.ShouldBe(0, run.Error);
        (await File.ReadAllBytesAsync(target)).ShouldBe(Plain(100));
    }

    [Test]
    public async Task Decrypt_WhenNoPassphrase_ShouldExitTwoNamingTheSetting()
    {
        var source = Encrypted("in/db.slbk", Plain(10), Passphrase);

        var run = await RunAsync(["decrypt-backup", "--in", source, "--out", Path.Combine(_dir, "out")], null);

        run.Exit.ShouldBe(2);
        run.Error.ShouldContain(PassphraseKey);
    }

    [Test]
    public async Task Decrypt_WhenNoArguments_ShouldExitTwo()
    {
        var run = await RunAsync(["decrypt-backup"]);

        run.Exit.ShouldBe(2);
    }

    [Test]
    public async Task Decrypt_WhenOutputExists_ShouldExitTwoAndLeaveIt()
    {
        var source = Encrypted("in/db.slbk", Plain(10), Passphrase);
        var target = Path.Combine(_dir, "out");
        await File.WriteAllTextAsync(target, "keep me");

        var run = await RunAsync(["decrypt-backup", "--in", source, "--out", target]);

        run.Exit.ShouldBe(2);
        (await File.ReadAllTextAsync(target)).ShouldBe("keep me");
    }

    [Test]
    public async Task Decrypt_WhenPartialPathIsSymlink_ShouldRefuse()
    {
        var source = Encrypted("in/db.slbk", Plain(10), Passphrase);
        var target = Path.Combine(_dir, "out");
        var victim = Path.Combine(_dir, "victim");
        await File.WriteAllTextAsync(victim, "untouched");
        File.CreateSymbolicLink(target + ".partial", victim);

        var run = await RunAsync(["decrypt-backup", "--in", source, "--out", target]);

        run.Exit.ShouldBe(2);
        (await File.ReadAllTextAsync(victim)).ShouldBe("untouched");
        File.Exists(target).ShouldBeFalse();
        new FileInfo(target + ".partial").LinkTarget.ShouldBe(victim);
    }

    [Test]
    public async Task DecryptBackup_WhenGivenAnArchive_ShouldGiveATarThatUnpacks()
    {
        var source = Encrypted("in/run.tar.slbk", await ArchiveAsync(), Passphrase);
        var target = Path.Combine(_dir, "out");
        var unpacked = Directory.CreateDirectory(Path.Combine(_dir, "unpacked")).FullName;
        Directory.CreateDirectory(target);

        var run = await RunAsync(["decrypt-backup", "--in", source, "--out", target]);
        using var tar = Process.Start("tar", ["-xf", Path.Combine(target, "run.tar"), "-C", unpacked]);
        await tar.WaitForExitAsync();

        run.Exit.ShouldBe(0, run.Error);
        tar.ExitCode.ShouldBe(0);
        (await File.ReadAllTextAsync(Path.Combine(unpacked, "database.sqlite"))).ShouldBe("rows");
        (await File.ReadAllTextAsync(Path.Combine(unpacked, "folders", "keys", "a", "ring.xml"))).ShouldBe("ring");
        (await File.ReadAllTextAsync(Path.Combine(unpacked, "files", "attachments", "one"))).ShouldBe("first");
    }

    [Test]
    public async Task RestoreBlobs_WhenObjectFailsToDecrypt_ShouldPutNothingForIt()
    {
        await EncryptedBlobAsync("in/good.slbk", "attachments/good", "text/plain", "good", Passphrase);
        await EncryptedBlobAsync("in/bad.slbk", "attachments/bad", "text/plain", "bad", OtherPassphrase);

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")]);

        run.Exit.ShouldBe(1);
        (await _store.ExistsAsync("attachments/good", CancellationToken.None)).ShouldBeTrue();
        (await _store.ExistsAsync("attachments/bad", CancellationToken.None)).ShouldBeFalse();
        run.Error.ShouldContain("bad.slbk");
        run.Error.ShouldContain("Files that could not be decrypted: 1. They need another passphrase, or they are damaged.");
        (run.Output + run.Error).ShouldNotContain(Passphrase);
    }

    [Test]
    public async Task RestoreBlobs_WhenObjectTruncated_ShouldPutNothingForIt()
    {
        await EncryptedBlobAsync("in/cut.slbk", "attachments/cut", "text/plain", "cut", Passphrase);
        var cipher = new FailingAfterWriteCipher(() => new BackupDecryptException("cut short"));

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")], cipher: cipher);

        run.Exit.ShouldBe(1);
        (await _store.ExistsAsync("attachments/cut", CancellationToken.None)).ShouldBeFalse();
        run.Error.ShouldContain("cut.slbk");
        Directory.GetFiles(_temp).ShouldBeEmpty();
    }

    [Test]
    public async Task RestoreBlobs_WhenStoreMisconfigured_ShouldExitOne()
    {
        await EncryptedBlobAsync("in/a.slbk", "attachments/one", "text/plain", "x", Passphrase);

        var run = await RunAsync(
            ["restore-blobs", "--in", Path.Combine(_dir, "in")],
            open: _ => throw new FormatException("SHIPLEAN_BLOB_S3 is not a connection string."));

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain("blob store from SHIPLEAN_BLOB_* could not be opened");
    }

    [Test]
    public async Task RestoreBlobs_WhenKeyAbsent_ShouldPutItWithContentTypeAndDisposeTheStore()
    {
        await EncryptedBlobAsync("in/g1/a.slbk", "attachments/one", "image/png", "pixels", Passphrase);
        var mode = default(UnixFileMode);
        var probe = new ProbeTarget(_store, _ =>
        {
            if (!OperatingSystem.IsWindows())
            {
                mode = File.GetUnixFileMode(Directory.GetFiles(_temp).Single());
            }
        });

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")], open: _ => probe);

        run.Exit.ShouldBe(0);
        await AssertBlobAsync("attachments/one", "image/png", "pixels");
        probe.Disposed.ShouldBe(1);
        mode.ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Directory.GetFiles(_temp).ShouldBeEmpty();
    }

    [Test]
    public async Task RestoreBlobs_WhenKeyExists_ShouldSkipUnlessOverwrite()
    {
        await PutAsync("attachments/one", "text/plain", "old");
        await EncryptedBlobAsync("in/a.slbk", "attachments/one", "text/html", "new", Passphrase);

        var skipped = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")]);
        await AssertBlobAsync("attachments/one", "text/plain", "old");
        var overwritten = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in"), "--overwrite"]);

        skipped.Exit.ShouldBe(0);
        skipped.Output.ShouldContain("Restored 0, skipped 1 (already in the store; not checked for being older), failed 0.");
        overwritten.Exit.ShouldBe(0);
        await AssertBlobAsync("attachments/one", "text/html", "new");
    }

    [TestCase("a", "b", false)]
    [TestCase("b", "a", false)]
    [TestCase("a", "b", true)]
    [TestCase("b", "a", true)]
    public async Task RestoreBlobs_WhenAKeyHasTwoVersions_ShouldRestoreTheNewest(string oldName, string newName, bool overwrite)
    {
        await EncryptedBlobAsync($"in/{oldName}.slbk", "attachments/one", "text/plain", "old", Passphrase, "v1");
        await EncryptedBlobAsync($"in/{newName}.slbk", "attachments/one", "text/html", "new", Passphrase, "v2");
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in")];

        var run = await RunAsync(overwrite ? [.. args, "--overwrite"] : args);

        run.Exit.ShouldBe(0, run.Error);
        await AssertBlobAsync("attachments/one", "text/html", "new");
        run.Output.ShouldContain("Restored 1, skipped 1 (already in the store; not checked for being older), failed 0.");
    }

    [Test]
    public async Task RestoreBlobs_WhenTheKeyWasThereBefore_ShouldNeedOverwrite()
    {
        await PutAsync("attachments/one", "text/plain", "before");
        await EncryptedBlobAsync("in/a.slbk", "attachments/one", "text/plain", "old", Passphrase, "v1");
        await EncryptedBlobAsync("in/b.slbk", "attachments/one", "text/plain", "new", Passphrase, "v2");

        var kept = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")]);
        await AssertBlobAsync("attachments/one", "text/plain", "before");
        var replaced = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in"), "--overwrite"]);

        kept.Exit.ShouldBe(0);
        replaced.Exit.ShouldBe(0);
        await AssertBlobAsync("attachments/one", "text/plain", "new");
    }

    [Test]
    public async Task RestoreBlobs_WhenEnvelopeDamaged_ShouldExitOneNamingFile()
    {
        var source = Encrypted("in/damaged.slbk", Encoding.UTF8.GetBytes("not an envelope"), Passphrase);

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")]);

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain(source);
    }

    [Test]
    public async Task RestoreBlobs_WhenTheStoreRefuses_ShouldNameTheKeyAndGoOn()
    {
        await EncryptedBlobAsync("in/a.slbk", "attachments/one", "text/plain", "x", Passphrase);
        await EncryptedBlobAsync("in/b.slbk", "attachments/two", "text/plain", "y", Passphrase);
        var probe = new ProbeTarget(_store, key =>
        {
            if (key == "attachments/one")
            {
                // As a request that timed out does, with nobody having asked to stop.
                throw new TaskCanceledException("timed out");
            }
        });

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")], open: _ => probe);

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain("the blob store refused 'attachments/one'");
        run.Error.ShouldContain("Fix the errors above, then run the same command again.");
        run.Output.ShouldContain("Restored 1, skipped 0 (already in the store; not checked for being older), failed 1.");
    }

    [Test]
    public async Task RestoreBlobs_WhenTheStoreRefusesAFileOfAnArchive_ShouldRestoreTheRest()
    {
        var source = Encrypted("in/run.tar.slbk", await ArchiveAsync(), Passphrase);
        var probe = new ProbeTarget(_store, key =>
        {
            if (key == "attachments/one")
            {
                throw new IOException("disk full");
            }
        });

        var run = await RunAsync(["restore-blobs", "--in", source], open: _ => probe);

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain("the blob store refused 'attachments/one'");
        await AssertBlobAsync("attachments/two", "text/plain", "second");
        run.Output.ShouldContain("Restored 1, skipped 0 (already in the store; not checked for being older), failed 1.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RestoreBlobs_WhenStopped_ShouldExitOneAndLeaveNoTempFile(bool archive)
    {
        var path = Encrypted("in/run.tar.slbk", await ArchiveAsync(), Passphrase);
        await EncryptedBlobAsync("folder/a.slbk", "attachments/one", "text/plain", "x", Passphrase);
        using var stop = new CancellationTokenSource();
        var during = 0;
        var probe = new ProbeTarget(_store, _ =>
        {
            during = Directory.GetFiles(_temp).Length;
            stop.Cancel();
        });

        var run = await RunAsync(
            ["restore-blobs", "--in", archive ? path : Path.Combine(_dir, "folder")], open: _ => probe, cancellationToken: stop.Token);

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain("Stopped before the end");
        during.ShouldBe(1);
        Directory.GetFiles(_temp).ShouldBeEmpty();
        probe.Disposed.ShouldBe(1);
    }

    [Test]
    public async Task RestoreBlobs_WhenGivenAnArchive_ShouldRestoreItsFiles()
    {
        var source = Encrypted("in/run.tar.slbk", await ArchiveAsync(), Passphrase);
        await PutAsync("attachments/two", "text/plain", "kept");

        var run = await RunAsync(["restore-blobs", "--in", source]);

        run.Exit.ShouldBe(0, run.Error);
        await AssertBlobAsync("attachments/one", "image/png", "first");
        await AssertBlobAsync("attachments/two", "text/plain", "kept");
        run.Output.ShouldContain("Restored 1, skipped 1 (already in the store; not checked for being older), failed 0.");
        run.Output.ShouldContain("decrypt-backup");
        (await _store.ListAsync(CancellationToken.None).CountAsync()).ShouldBe(2);
        Directory.GetFiles(_temp).ShouldBeEmpty();
    }

    [Test]
    public async Task RestoreBlobs_WhenTheArchiveHasABadLaterEntry_ShouldRestoreNothing()
    {
        using var tar = new MemoryStream();
        await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            var good = new PaxTarEntry(TarEntryType.RegularFile, "files/attachments/good", [new("BACKUP.contentType", "text/plain")])
            {
                DataStream = new MemoryStream("good"u8.ToArray()),
            };
            await writer.WriteEntryAsync(good);
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "elsewhere/bad"));
        }

        var source = Encrypted("in/run.tar.slbk", tar.ToArray(), Passphrase);

        var run = await RunAsync(["restore-blobs", "--in", source]);

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain(source);
        run.Error.ShouldContain("elsewhere/bad");
        run.Error.ShouldContain("Nothing was restored");
        (await _store.ExistsAsync("attachments/good", CancellationToken.None)).ShouldBeFalse();
        Directory.GetFiles(_temp).ShouldBeEmpty();
    }

    [Test]
    public async Task RestoreBlobs_WhenTheArchiveHasTheWrongPassphrase_ShouldNameTheFileOnly()
    {
        var source = Encrypted("in/run.tar.slbk", await ArchiveAsync(), Passphrase);

        var run = await RunAsync(["restore-blobs", "--in", source], OtherPassphrase);

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain(source);
        (run.Output + run.Error).ShouldNotContain(OtherPassphrase);
        (await _store.ListAsync(CancellationToken.None).CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task RestoreBlobs_WhenGivenAnotherKindOfFile_ShouldExitTwo()
    {
        var source = Encrypted("in/db.dump.slbk", Plain(10), Passphrase);

        var run = await RunAsync(["restore-blobs", "--in", source]);

        run.Exit.ShouldBe(2);
        run.Error.ShouldContain("not a folder or a .tar.slbk file");
    }

    [Test]
    public async Task Usage_WhenPrinted_ShouldNameTheAppsOwnSettings()
    {
        var options = new BackupCliOptions(
            new BackupsOptions("acme", "Acme", "ACME_BK_") { FilesName = "recordings" }, _ => _store, "ACME_STORE_*", FileCopyMode.OneObjectPerFile);
        var error = new StringWriter();

        var exit = await BackupCli.RunAsync(
            ["restore-blobs"], TextReader.Null, TextWriter.Null, error, new ConfigurationBuilder().Build(), options);

        exit.ShouldBe(2);
        error.ToString().ShouldContain("ACME_BK_PASSPHRASE");
        error.ToString().ShouldContain("ACME_STORE_*");
        error.ToString().ShouldContain("--overwrite replaces files that are in the store already, newer ones included.");
        error.ToString().ShouldContain("folder of recordings .slbk objects");
        error.ToString().ShouldNotContain("SHIPLEAN", Case.Insensitive);
    }

    [TestCase("versioned/g1/v1", "versioned/g1/v2")]
    [TestCase("attachments/g1", "versioned/g1/v2")]
    [TestCase("attachments/g1", "attachments/g2")]
    public async Task RestoreBlobs_WhenTheNewestCopyIsCut_ShouldEndWithItOnceItIsDownloadedAgain(string older, string newer)
    {
        await CopyAsync(older, "attachments/one", "old", Passphrase);
        var newest = await CopyAsync(newer, "attachments/one", "new", Passphrase);
        await File.WriteAllBytesAsync(newest, (await File.ReadAllBytesAsync(newest))[..5]);
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in")];

        var first = await RunAsync(args);
        var afterFirst = await _store.ExistsAsync("attachments/one", CancellationToken.None);
        await CopyAsync(newer, "attachments/one", "new", Passphrase);
        var second = await RunAsync(args);

        first.Exit.ShouldBe(1);
        first.Error.ShouldContain($"attachments/one.slbk: not restored, because the newer copy {newer}/attachments/one.slbk failed.");
        first.Error.ShouldContain("A damaged file: download it again and run the same command again");
        first.Error.ShouldNotContain("--overwrite");
        first.Output.ShouldContain("Restored 0, skipped 0 (already in the store; not checked for being older), failed 1.");
        afterFirst.ShouldBeFalse();
        second.Exit.ShouldBe(0, second.Error);
        await AssertBlobAsync("attachments/one", "text/plain", "new");
    }

    [Test]
    public async Task RestoreBlobs_WhenTheDamagedNewestCopyIsTakenOut_ShouldRestoreTheOlderOne()
    {
        await CopyAsync("versioned/g1/v1", "attachments/one", "old", Passphrase);
        var newest = await CopyAsync("versioned/g1/v2", "attachments/one", "new", OtherPassphrase);
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in")];

        var first = await RunAsync(args);
        File.Delete(newest);
        var second = await RunAsync(args);

        first.Error.ShouldContain("An older copy is restored only once the newer one is out of the folder.");
        second.Exit.ShouldBe(0, second.Error);
        await AssertBlobAsync("attachments/one", "text/plain", "old");
    }

    [TestCase(false, "Restored 0, skipped 1 (already in the store; not checked for being older), failed 1.")]
    [TestCase(true, "Restored 0, skipped 0")]
    public async Task RestoreBlobs_WhenTheStoreHasTheKeyAndTheNewestCopyIsCut_ShouldKeepTheStoresFile(bool overwrite, string summary)
    {
        await PutAsync("attachments/one", "text/plain", "live");
        await CopyAsync("versioned/g1/v1", "attachments/one", "old", Passphrase);
        await CopyAsync("versioned/g1/v2", "attachments/one", "new", OtherPassphrase);
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in")];

        var run = await RunAsync(overwrite ? [.. args, "--overwrite"] : args);

        run.Exit.ShouldBe(1);
        run.Output.ShouldContain(summary);
        await AssertBlobAsync("attachments/one", "text/plain", "live");
    }

    [Test]
    public async Task RestoreBlobs_WhenTheStoreHoldsANewerFileAndRefusesAnother_ShouldKeepItWhenRunAgain()
    {
        await PutAsync("attachments/one", "text/plain", "live");
        await CopyAsync("attachments/g1", "attachments/one", "old", Passphrase);
        await CopyAsync("attachments/g1", "attachments/two", "second", Passphrase);
        var refusing = new ProbeTarget(_store, _ => throw new IOException("disk full"));
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in")];

        var first = await RunAsync(args, open: _ => refusing);
        var second = await RunAsync(args);

        first.Exit.ShouldBe(1);
        first.Error.ShouldContain("run the same command again");
        first.Error.ShouldNotContain("--overwrite");
        first.Error.ShouldNotContain("passphrase");
        second.Exit.ShouldBe(0, second.Error);
        await AssertBlobAsync("attachments/one", "text/plain", "live");
        await AssertBlobAsync("attachments/two", "text/plain", "second");
    }

    [Test]
    public async Task RestoreBlobs_WhenTheStoreRefusesTheNewestCopyOnce_ShouldEndWithItWhenRunAgain()
    {
        await CopyAsync("versioned/g1/v1", "attachments/one", "old", Passphrase);
        await CopyAsync("versioned/g1/v2", "attachments/one", "new", Passphrase);
        var puts = 0;
        var refusingOnce = new ProbeTarget(_store, _ =>
        {
            if (++puts == 1)
            {
                throw new IOException("busy");
            }
        });
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in")];

        var first = await RunAsync(args, open: _ => refusingOnce);
        var second = await RunAsync(args);

        first.Exit.ShouldBe(1);
        puts.ShouldBe(1);
        second.Exit.ShouldBe(0, second.Error);
        await AssertBlobAsync("attachments/one", "text/plain", "new");
    }

    [Test]
    public async Task RestoreBlobs_WhenStoppedAndRunAgain_ShouldEndWithTheNewestCopies()
    {
        foreach (var key in new[] { "attachments/one", "attachments/two" })
        {
            await CopyAsync("versioned/g1/v1", key, "old", Passphrase);
            await CopyAsync("versioned/g1/v2", key, "new", Passphrase);
        }

        using var stop = new CancellationTokenSource();
        var puts = 0;
        var stopping = new ProbeTarget(_store, _ =>
        {
            if (++puts == 2)
            {
                stop.Cancel();
            }
        });
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in")];

        var first = await RunAsync(args, open: _ => stopping, cancellationToken: stop.Token);
        var second = await RunAsync(args);

        first.Exit.ShouldBe(1);
        first.Error.ShouldContain("Run the same command again");
        second.Exit.ShouldBe(0, second.Error);
        await AssertBlobAsync("attachments/one", "text/plain", "new");
        await AssertBlobAsync("attachments/two", "text/plain", "new");
    }

    // The advice is followed to the letter; without --overwrite the second run would skip the stale file and report success.
    [TestCase("refused")]
    [TestCase("cut")]
    [TestCase("stopped")]
    public async Task RestoreBlobs_WhenARunWithOverwriteIsRunAgain_ShouldReplaceTheRest(string how)
    {
        await PutAsync("attachments/one", "text/plain", "stale");
        await PutAsync("attachments/two", "text/plain", "stale");
        await CopyAsync("attachments/g1", "attachments/one", "new", Passphrase);
        var two = await CopyAsync("attachments/g1", "attachments/two", "new", Passphrase);
        if (how == "cut")
        {
            await File.WriteAllBytesAsync(two, (await File.ReadAllBytesAsync(two))[..5]);
        }

        using var stop = new CancellationTokenSource();
        var target = new ProbeTarget(_store, key =>
        {
            if (how == "refused" && key == "attachments/two")
            {
                throw new IOException("busy");
            }

            if (how == "stopped")
            {
                stop.Cancel();
            }
        });
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in"), "--overwrite"];

        var first = await RunAsync(args, open: _ => target, cancellationToken: stop.Token);
        await CopyAsync("attachments/g1", "attachments/two", "new", Passphrase);
        var second = await RunAsync(args);

        first.Exit.ShouldBe(1);
        first.Error.ShouldContain("run the same command again", Case.Insensitive);
        first.Error.ShouldNotContain("--overwrite");
        second.Exit.ShouldBe(0, second.Error);
        await AssertBlobAsync("attachments/one", "text/plain", "new");
        await AssertBlobAsync("attachments/two", "text/plain", "new");
    }

    [Test]
    public async Task RestoreBlobs_WhenTheWholeDestinationWasDownloaded_ShouldLeaveTheDatabaseBackupsAlone()
    {
        Encrypted("in/p/database/shiplean-20260301T120000Z-0123abcd-g1.dump.slbk", Plain(10), OtherPassphrase);
        await CopyAsync("p/attachments/g1", "attachments/one", "new", Passphrase);

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")]);

        run.Exit.ShouldBe(0, run.Error);
        run.Output.ShouldContain("Database backups left alone: 1.");
        run.Output.ShouldContain("Restored 1, skipped 0");
    }

    // Only what is certainly a backup of this app's database is left alone: a file's own key may look like anything.
    [TestCase("in/database/other-20260301T120000Z-0123abcd-g1.dump.slbk")]
    [TestCase("in/attachments/g1/shiplean-20260301T120000Z-0123abcd-g1.dump.slbk")]
    [TestCase("in/attachments/g1/database/shiplean-20260301T120000Z-0123abcd-g1.dump.slbk")]
    public async Task RestoreBlobs_WhenAnotherObjectDoesNotDecrypt_ShouldFail(string path)
    {
        await CopyAsync("attachments/g1", "attachments/one", "new", Passphrase);
        Encrypted(path, Plain(10), OtherPassphrase);

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")]);

        run.Exit.ShouldBe(1);
        run.Output.ShouldContain("failed 1.");
    }

    // Copies left from before the app moved its files into the archive are old, and the archive holds the newer ones.
    [Test]
    public async Task RestoreBlobs_WhenTheAppMovedItsFilesIntoTheArchive_ShouldEndWithTheArchivesFiles()
    {
        Encrypted("in/database/shiplean-20260301T120000Z-0123abcd-g1.tar.slbk", Plain(10), OtherPassphrase);
        var newest = Encrypted("in/database/shiplean-20260302T120000Z-0123abcd-g1.tar.slbk", await ArchiveAsync(), Passphrase);
        await CopyAsync("attachments/g1", "attachments/one", "old", Passphrase);

        var folder = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")], files: FileCopyMode.InRunArchive);
        var puts = await _store.ListAsync(CancellationToken.None).CountAsync();
        var file = await RunAsync(["restore-blobs", "--in", newest], files: FileCopyMode.InRunArchive);

        folder.Exit.ShouldBe(2);
        folder.Error.ShouldContain($"give one file as --in: {newest}");
        puts.ShouldBe(0);
        file.Exit.ShouldBe(0, file.Error);
        await AssertBlobAsync("attachments/one", "image/png", "first");
        await AssertBlobAsync("attachments/two", "text/plain", "second");
    }

    [Test]
    public async Task RestoreBlobs_WhenTheFolderOfAnArchiveAppHasNoBackups_ShouldRestoreNothing()
    {
        await CopyAsync("attachments/g1", "attachments/one", "old", Passphrase);

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")], files: FileCopyMode.InRunArchive);

        run.Exit.ShouldBe(2);
        run.Error.ShouldContain("give one file as --in: the newest .tar.slbk file");
        (await _store.ExistsAsync("attachments/one", CancellationToken.None)).ShouldBeFalse();
    }

    // The app's version moved the files into the archive, and this backup was made before that.
    [Test]
    public async Task RestoreBlobs_WhenTheBackupIsFromBeforeTheMove_ShouldRestoreTheCopies()
    {
        Encrypted("in/database/shiplean-20260301T120000Z-0123abcd-g1.dump.slbk", Plain(10), Passphrase);
        await CopyAsync("attachments/g1", "attachments/one", "copied", Passphrase);

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")], files: FileCopyMode.InRunArchive);

        run.Exit.ShouldBe(0, run.Error);
        await AssertBlobAsync("attachments/one", "text/plain", "copied");
    }

    // The archive of an app with a key folder: its files are copied one by one, whatever passphrase the archive has.
    [Test]
    public async Task RestoreBlobs_WhenArchivesHoldNoFiles_ShouldLeaveThemAloneAndSayNothingIsInThem()
    {
        var archive = Encrypted("in/database/shiplean-20260302T120000Z-0123abcd-g2.tar.slbk", await ArchiveAsync(withFiles: false), OtherPassphrase);
        await CopyAsync("attachments/g1", "attachments/one", "copied", Passphrase);

        var folder = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")]);
        var file = await RunAsync(["restore-blobs", "--in", archive], OtherPassphrase);

        folder.Exit.ShouldBe(0, folder.Error);
        folder.Output.ShouldContain("Database backups left alone: 1.");
        await AssertBlobAsync("attachments/one", "text/plain", "copied");
        file.Exit.ShouldBe(0, file.Error);
        file.Output.ShouldContain("This backup holds no files.");
    }

    [Test]
    public async Task RestoreBlobs_WhenTheFolderHoldsDatabaseBackupsOnly_ShouldExitTwo()
    {
        Encrypted("in/database/shiplean-20260301T120000Z-0123abcd-g1.dump.slbk", Plain(10), Passphrase);

        var run = await RunAsync(["restore-blobs", "--in", Path.Combine(_dir, "in")]);

        run.Exit.ShouldBe(2);
        run.Error.ShouldContain("nothing to restore");
        run.Error.ShouldContain("give the newest .tar.slbk file as --in");
    }

    [Test]
    public void Stop_WhenSignalledTwice_ShouldCancelOnceAndThenLetTheProcessEnd()
    {
        using var stop = new StopSignals(CancellationToken.None);
        var (first, second) = (new PosixSignalContext(PosixSignal.SIGTERM), new PosixSignalContext(PosixSignal.SIGTERM));

        stop.Stop(first);
        var cancelled = stop.Token.IsCancellationRequested;
        stop.Stop(second);

        cancelled.ShouldBeTrue();
        (first.Cancel, second.Cancel).ShouldBe((true, false));
    }

    [TestCase(Passphrase, OtherPassphrase)]
    [TestCase(OtherPassphrase, Passphrase)]
    public async Task RestoreBlobs_WhenOneFolderHoldsTwoGenerations_ShouldEndWithTheNewestInEitherOrder(string first, string second)
    {
        // OtherPassphrase is generation 1's, Passphrase generation 2's.
        await CopyAsync("attachments/g1", "attachments/one", "old", OtherPassphrase);
        await CopyAsync("attachments/g1", "attachments/gone", "only in one", OtherPassphrase);
        await CopyAsync("attachments/g2", "attachments/one", "new", Passphrase);
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in")];

        var one = await RunAsync(args, first);
        var two = await RunAsync(args, second);

        one.Error.ShouldContain("run the same command again with that generation's passphrase");
        two.Output.ShouldContain("not checked for being older");
        await AssertBlobAsync("attachments/one", "text/plain", "new");
        await AssertBlobAsync("attachments/gone", "text/plain", "only in one");
    }

    [Test]
    public async Task RestoreBlobs_WhenEachGenerationHasItsFolder_ShouldEndWithTheNewestRunNewestFirst()
    {
        await CopyAsync("attachments/g1", "attachments/one", "old", OtherPassphrase);
        await CopyAsync("attachments/g1", "attachments/gone", "only in one", OtherPassphrase);
        await CopyAsync("attachments/g2", "attachments/one", "new", Passphrase);
        var folders = Path.Combine(_dir, "in", "attachments");

        var newer = await RunAsync(["restore-blobs", "--in", Path.Combine(folders, "g2")]);
        var older = await RunAsync(["restore-blobs", "--in", Path.Combine(folders, "g1")], OtherPassphrase);

        newer.Exit.ShouldBe(0, newer.Error);
        older.Exit.ShouldBe(0, older.Error);
        older.Output.ShouldContain("Restored 1, skipped 1 (already in the store; not checked for being older), failed 0.");
        await AssertBlobAsync("attachments/one", "text/plain", "new");
        await AssertBlobAsync("attachments/gone", "text/plain", "only in one");
    }

    // The same key without a version and with one, in the destination's folders and under names that say nothing.
    [TestCase("attachments/g1/attachments/one", "versioned/g1/v1/attachments/one", false)]
    [TestCase("attachments/g1/attachments/one", "versioned/g1/v1/attachments/one", true)]
    [TestCase("a", "b", false)]
    [TestCase("a", "b", true)]
    [TestCase("b", "a", false)]
    [TestCase("b", "a", true)]
    public async Task RestoreBlobs_WhenAKeyHasACopyWithAndWithoutAVersion_ShouldRestoreTheVersioned(string plain, string versioned, bool overwrite)
    {
        await EncryptedBlobAsync($"in/{plain}.slbk", "attachments/one", "text/plain", "old", Passphrase);
        await EncryptedBlobAsync($"in/{versioned}.slbk", "attachments/one", "text/html", "new", Passphrase, "v1");
        string[] args = ["restore-blobs", "--in", Path.Combine(_dir, "in")];

        var run = await RunAsync(overwrite ? [.. args, "--overwrite"] : args);

        run.Exit.ShouldBe(0, run.Error);
        await AssertBlobAsync("attachments/one", "text/html", "new");
    }

    [Test]
    public async Task RestoreBlobs_WhenAnArchiveIsCutWhereAnEntryEnds_ShouldRestoreNothing()
    {
        // The real cipher writes records of 1 MiB, so the first record alone is a tar that ends with a whole entry.
        const int Record = 1_048_576;
        var cipher = new AesGcmBackupCipher(Options);
        using var tar = new MemoryStream();
        long firstEntryEnd;
        await using (var writer = new BackupArchiveWriter(tar))
        {
            await writer.AddFileAsync("attachments/one", "text/plain", new MemoryStream(new byte[Record - 1536]));
            firstEntryEnd = tar.Length;
            await writer.AddFileAsync("attachments/two", "text/plain", Text("second"));
        }

        using var encrypted = new MemoryStream();
        await using (var encryptor = cipher.OpenEncryptor(encrypted, Passphrase))
        {
            await encryptor.WriteAsync(tar.ToArray());
        }

        var source = Path.Combine(_dir, "run.tar.slbk");
        // The header, then one record: its flags and length, the bytes and the tag.
        await File.WriteAllBytesAsync(source, encrypted.ToArray()[..(36 + 5 + Record + 16)]);

        var run = await RunAsync(["restore-blobs", "--in", source], cipher: cipher);

        firstEntryEnd.ShouldBe(Record);
        run.Exit.ShouldBe(1);
        run.Error.ShouldContain("its final record is missing");
        (await _store.ListAsync(CancellationToken.None).CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task RestoreBlobs_WhenTheDiskIsFull_ShouldAdviseAboutSpaceNotThePassphrase()
    {
        var source = Encrypted("in/run.tar.slbk", await ArchiveAsync(), Passphrase);
        var cipher = new FailingAfterWriteCipher(() => new IOException("No space left on device"));

        var run = await RunAsync(["restore-blobs", "--in", source], cipher: cipher);

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain("No space left on device");
        run.Error.ShouldContain("set SHIPLEAN_BACKUP_TEMP");
        run.Error.ShouldNotContain("passphrase");
    }

    [TestCase("--passphrase=hunter2")]
    [TestCase("--in", "--Passphrase=hunter2")]
    public async Task Usage_WhenAPassphraseIsGivenAsAnArgument_ShouldNotRepeatIt(params string[] rest)
    {
        var run = await RunAsync(["restore-blobs", .. rest]);

        run.Exit.ShouldBe(2);
        run.Error.ShouldContain("'--passphrase=...'");
        (run.Output + run.Error).ShouldNotContain("hunter2");
    }

    [Test]
    public async Task Decrypt_WhenOneFileOfAFolderFails_ShouldExitOne()
    {
        Encrypted("in/good.slbk", Plain(10), Passphrase);
        Encrypted("in/bad.slbk", Plain(10), OtherPassphrase);
        var target = Path.Combine(_dir, "out");

        var run = await RunAsync(["decrypt-backup", "--in", Path.Combine(_dir, "in"), "--out", target]);

        run.Exit.ShouldBe(1);
        File.Exists(Path.Combine(target, "good")).ShouldBeTrue();
        File.Exists(Path.Combine(target, "bad")).ShouldBeFalse();
    }

    [Test]
    public async Task Decrypt_WhenWriting_ShouldKeepThePartialFileToItsOwner()
    {
        var source = Encrypted("in/db.slbk", Plain(10), Passphrase);
        var target = Path.Combine(_dir, "out");
        var mode = default(UnixFileMode);
        var cipher = new FailingAfterWriteCipher(() =>
        {
            if (!OperatingSystem.IsWindows())
            {
                mode = File.GetUnixFileMode(target + ".partial");
            }

            return new BackupDecryptException("cut short");
        });

        await RunAsync(["decrypt-backup", "--in", source, "--out", target], cipher: cipher);

        mode.ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Test]
    public void Handles_WhenUnknownVerb_ShouldBeFalse()
    {
        BackupCli.Handles("serve").ShouldBeFalse();
        BackupCli.Handles("decrypt-backup").ShouldBeTrue();
        BackupCli.Handles("restore-blobs").ShouldBeTrue();
    }

    private Task<CliRun> RunAsync(
        string[] args, string? passphrase = Passphrase, TextReader? input = null, IBackupCipher? cipher = null,
        Func<IConfiguration, IBackupFileTarget>? open = null, FileCopyMode files = FileCopyMode.OneObjectPerFile,
        CancellationToken cancellationToken = default)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SHIPLEAN_BACKUP_TEMP"] = _temp, [PassphraseKey] = passphrase })
            .Build();
        var options = new BackupCliOptions(Options, open ?? (_ => _store), "SHIPLEAN_BLOB_*", files);
        return RunCoreAsync(args, input ?? TextReader.Null, configuration, options, cipher ?? _cipher, cancellationToken);
    }

    private static async Task<CliRun> RunCoreAsync(
        string[] args, TextReader input, IConfiguration configuration, BackupCliOptions options, IBackupCipher cipher,
        CancellationToken cancellationToken)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await BackupCliRunner.RunAsync(args, input, output, error, configuration, options, cipher, cancellationToken);
        return new CliRun(exit, output.ToString(), error.ToString());
    }

    private static byte[] Plain(int size) => Enumerable.Range(0, size).Select(i => (byte)(i * 31 % 251)).ToArray();

    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    private static async Task<byte[]> ArchiveAsync(bool withFiles = true)
    {
        using var tar = new MemoryStream();
        await using (var writer = new BackupArchiveWriter(tar))
        {
            await writer.AddDatabaseAsync("sqlite", Text("rows"));
            await writer.AddFolderFileAsync("keys", "a/ring.xml", Text("ring"));
            if (withFiles)
            {
                await writer.AddFileAsync("attachments/one", "image/png", Text("first"));
                await writer.AddFileAsync("attachments/two", "text/plain", Text("second"));
            }
        }

        return tar.ToArray();
    }

    private string Encrypted(string relativePath, byte[] plain, string passphrase)
    {
        var path = Path.Combine(_dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        using (var encryptor = _cipher.OpenEncryptor(file, passphrase))
        {
            encryptor.Write(plain);
        }

        return path;
    }

    private async Task EncryptedBlobAsync(
        string relativePath, string key, string contentType, string content, string passphrase, string? version = null)
    {
        using var envelope = new MemoryStream();
        await BackupFileEnvelope.WriteAsync(envelope, new BackupFile(key, version), contentType, Text(content), CancellationToken.None);
        Encrypted(relativePath, envelope.ToArray(), passphrase);
    }

    // A copy of a key where the destination keeps it, such as in "versioned/g1/v2".
    private async Task<string> CopyAsync(string folder, string key, string content, string passphrase)
    {
        var parts = folder.Split('/');
        var relative = $"in/{folder}/{key}.slbk";
        await EncryptedBlobAsync(relative, key, "text/plain", content, passphrase, parts.Length == 3 ? parts[2] : null);
        return Path.Combine(_dir, relative);
    }

    private Task PutAsync(string key, string contentType, string content) =>
        _store.PutAsync(key, Text(content), contentType, CancellationToken.None);

    private async Task AssertBlobAsync(string key, string contentType, string content)
    {
        var blob = (await _store.OpenAsync(key, CancellationToken.None)).ShouldNotBeNull();
        blob.ContentType.ShouldBe(contentType);
        using var reader = new StreamReader(blob.Content);
        (await reader.ReadToEndAsync()).ShouldBe(content);
    }
}
