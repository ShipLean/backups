using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using Microsoft.Extensions.Configuration;
using ShipLean.Backups.Cli;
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
        run.Error.ShouldContain("--overwrite after the first");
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
        skipped.Output.ShouldContain("Restored 0, skipped 1 (already in the store), failed 0.");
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
        run.Output.ShouldContain("Restored 1, skipped 1 (already in the store), failed 0.");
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
        run.Error.ShouldContain("run again with --overwrite");
        run.Output.ShouldContain("Restored 1, skipped 0 (already in the store), failed 1.");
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
        run.Output.ShouldContain("Restored 1, skipped 0 (already in the store), failed 1.");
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
        run.Output.ShouldContain("Restored 1, skipped 1 (already in the store), failed 0.");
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
            new BackupsOptions("acme", "Acme", "ACME_BK_") { FilesName = "recordings" }, _ => _store, "ACME_STORE_*");
        var error = new StringWriter();

        var exit = await BackupCli.RunAsync(
            ["restore-blobs"], TextReader.Null, TextWriter.Null, error, new ConfigurationBuilder().Build(), options);

        exit.ShouldBe(2);
        error.ToString().ShouldContain("ACME_BK_PASSPHRASE");
        error.ToString().ShouldContain("ACME_STORE_*");
        error.ToString().ShouldContain("folder of recordings .slbk objects");
        error.ToString().ShouldNotContain("SHIPLEAN", Case.Insensitive);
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
        Func<IConfiguration, IBackupFileTarget>? open = null, CancellationToken cancellationToken = default)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SHIPLEAN_BACKUP_TEMP"] = _temp, [PassphraseKey] = passphrase })
            .Build();
        var options = new BackupCliOptions(Options, open ?? (_ => _store), "SHIPLEAN_BLOB_*");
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

    private static async Task<byte[]> ArchiveAsync()
    {
        using var tar = new MemoryStream();
        await using (var writer = new BackupArchiveWriter(tar))
        {
            await writer.AddDatabaseAsync("sqlite", Text("rows"));
            await writer.AddFolderFileAsync("keys", "a/ring.xml", Text("ring"));
            await writer.AddFileAsync("attachments/one", "image/png", Text("first"));
            await writer.AddFileAsync("attachments/two", "text/plain", Text("second"));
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
