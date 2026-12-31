using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Job;

// What goes into a run's object, and that nothing half written is ever stored.
public class BackupJobContentTests
{
    private const string Cancelled = "cancel";

    private static readonly BackupFileRules Archived = new(FileCopyMode.InRunArchive);
    private static readonly BackupFileRules ArchivedLenient = new(FileCopyMode.InRunArchive, unreadable: UnreadableFileRule.CountAndContinue);

    private DirectoryInfo _folder = null!;

    [SetUp]
    public void CreateFolder()
    {
        _folder = Directory.CreateTempSubdirectory("backups-job-folder-");
        Directory.CreateDirectory(Path.Combine(_folder.FullName, "sub"));
        File.WriteAllText(Path.Combine(_folder.FullName, ".hidden"), "one");
        File.WriteAllText(Path.Combine(_folder.FullName, "sub", "key.xml"), "two");
    }

    [TearDown]
    public void DeleteFolder() => _folder.Delete(recursive: true);

    [Test]
    public async Task Run_WhenFoldersAdded_ShouldWriteOneArchiveWithDatabaseAndFolders()
    {
        using var job = new JobHarness { Folders = [new BackupFolder("keys", _folder.FullName)] };
        var config = JobHarness.Config();

        var run = await job.RunAsync(config);

        run.DatabaseObjectKey.ShouldNotBeNull().ShouldEndWith("-g1.tar.slbk");
        (await job.KeysAsync()).ShouldBe([run.DatabaseObjectKey]);
        (await job.ArchiveAsync(run, config)).ShouldBe(
            ["database.dump||DATABASE-COPY", "keys/.hidden||one", "keys/sub/key.xml||two"]);
        job.Temp.GetFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Run_WhenFilesGoInTheArchive_ShouldHoldThemAndCopyNoneSeparately()
    {
        var files = new InMemoryBackupFiles(Archived);
        await files.PutAsync("a", new MemoryStream("first"u8.ToArray()), "text/plain", CancellationToken.None);
        await files.PutAsync("b/c", new MemoryStream("second"u8.ToArray()), "image/png", CancellationToken.None);
        using var job = new JobHarness { Files = files };
        var config = JobHarness.Config(files: true);

        var run = await job.RunAsync(config);

        (await job.KeysAsync()).ShouldBe([run.DatabaseObjectKey!]);
        (await job.ArchiveAsync(run, config)).ShouldBe(
            ["database.dump||DATABASE-COPY", "a|text/plain|first", "b/c|image/png|second"]);
        run.FilesCopied.ShouldBe(2);
        run.FilesBytes.ShouldBe(11);
    }

    [Test]
    public async Task Run_WhenFilesInTheArchiveAreOff_ShouldHoldTheDatabaseAlone()
    {
        using var job = new JobHarness { Files = new JobSource(Archived, "a") };
        var config = JobHarness.Config(files: false);

        var run = await job.RunAsync(config);

        run.DatabaseObjectKey.ShouldNotBeNull().ShouldEndWith(".tar.slbk");
        (await job.ArchiveAsync(run, config)).ShouldBe(["database.dump||DATABASE-COPY"]);
        run.FilesCopied.ShouldBe(0);
    }

    [Test]
    public async Task Run_WhenAKeyIsListedTwice_ShouldHoldItOnce()
    {
        using var job = new JobHarness { Files = new JobSource(Archived, "a", "a") };
        var config = JobHarness.Config(files: true);

        var run = await job.RunAsync(config);

        run.State.ShouldBe(BackupRunState.Succeeded);
        run.FilesCopied.ShouldBe(1);
        (await job.ArchiveAsync(run, config)).ShouldBe(["database.dump||DATABASE-COPY", "a|text/plain|content of a"]);
    }

    [Test]
    public async Task Run_WhenAFileCannotSeek_ShouldStillHoldIt()
    {
        var source = new JobSource(Archived, "a")
        {
            Open = _ => new BackupFileContent(new Unseekable("streamed"u8.ToArray()), "text/plain"),
        };
        using var job = new JobHarness { Files = source };
        var config = JobHarness.Config(files: true);

        var run = await job.RunAsync(config);

        (await job.ArchiveAsync(run, config)).ShouldBe(["database.dump||DATABASE-COPY", "a|text/plain|streamed"]);
        run.FilesBytes.ShouldBe(8);
        job.Temp.GetFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Run_WhenArchivedFilesAreUnreadableAndCounted_ShouldSucceedAndSayHowMany()
    {
        var source = new JobSource(ArchivedLenient, "a", "b");
        source.Open = key => key == "a" ? null : new BackupFileContent(new MemoryStream("x"u8.ToArray()), "text/plain");
        using var job = new JobHarness { Files = source };

        var run = await job.RunAsync(JobHarness.Config(files: true));

        run.State.ShouldBe(BackupRunState.Succeeded);
        run.FilesMissing.ShouldBe(1);
        run.FilesCopied.ShouldBe(1);
    }

    [Test]
    public async Task Run_WhenAnArchivedFileShrinks_ShouldFailAndStoreNothing()
    {
        var source = new JobSource(ArchivedLenient, "a", "b")
        {
            Open = _ => new BackupFileContent(new Shrunk("short"u8.ToArray()), "text/plain"),
        };
        using var job = new JobHarness { Files = source };

        var run = await job.RunAsync(JobHarness.Config(files: true));

        run.State.ShouldBe(BackupRunState.Failed);
        run.Error.ShouldNotBeNull().ShouldStartWith("Copying the files failed: 'files/a' ended before its");
        run.DatabaseObjectKey.ShouldBeNull();
        (await job.KeysAsync()).ShouldBeEmpty();
        job.Temp.GetFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Run_WhenTheArchiveRefusesAFile_ShouldFailWithItsMessage()
    {
        var source = new JobSource(ArchivedLenient, "a")
        {
            Open = _ => new BackupFileContent(new MemoryStream([1]), "text/\nplain"),
        };
        using var job = new JobHarness { Files = source };

        var run = await job.RunAsync(JobHarness.Config(files: true));

        run.State.ShouldBe(BackupRunState.Failed);
        run.Error.ShouldNotBeNull().ShouldStartWith("Copying the files failed: The content type of 'files/a' holds a line feed");
        (await job.KeysAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Run_WhenRequiredFolderMissing_ShouldFailNamingIt()
    {
        var path = Path.Combine(_folder.FullName, "nothing-here");
        using var job = new JobHarness { Folders = [new BackupFolder("keys", path)] };

        var run = await job.RunAsync(JobHarness.Config());

        run.State.ShouldBe(BackupRunState.Failed);
        run.Error.ShouldBe($"Copying the folders failed: The folder 'keys' is missing or can't be opened: {path}");
        (await job.KeysAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Run_WhenOptionalFolderMissing_ShouldLeaveItOut()
    {
        var path = Path.Combine(_folder.FullName, "nothing-here");
        using var job = new JobHarness { Folders = [new BackupFolder("keys", path, Required: false)] };
        var config = JobHarness.Config();

        var run = await job.RunAsync(config);

        run.State.ShouldBe(BackupRunState.Succeeded);
        (await job.ArchiveAsync(run, config)).ShouldBe(["database.dump||DATABASE-COPY"]);
    }

    [Test]
    public async Task Run_WhenAFolderMayNotBeRead_ShouldSayWhichAndWhy()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Ignore("Needs a user that file modes apply to.");
            return;
        }

        var closed = Path.Combine(_folder.FullName, "sub");
        using var job = new JobHarness { Folders = [new BackupFolder("keys", _folder.FullName)] };
        File.SetUnixFileMode(closed, UnixFileMode.None);
        try
        {
            var run = await job.RunAsync(JobHarness.Config());

            run.Error.ShouldBe($"Copying the folders failed: The folder 'keys' can't be read: Access to the path '{closed}' is denied.");
        }
        finally
        {
            File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Closing the encryptor or the archive after a failure writes a valid end, so only the job keeps half a backup out.
    [TestCase("throw", false)]
    [TestCase("throw", true)]
    [TestCase(Cancelled, false)]
    [TestCase(Cancelled, true)]
    [TestCase("swallowed", false)]
    [TestCase("swallowed", true)]
    public async Task Run_WhenTheCopyStopsAfterAMegabyte_ShouldStoreNothing(string how, bool archive)
    {
        using var job = new JobHarness { RealCipher = true, Folders = archive ? [new BackupFolder("keys", _folder.FullName)] : [] };
        using var stopping = new CancellationTokenSource();
        var written = 0L;
        job.Database.Copy = async (output, token) =>
        {
            await output.WriteAsync(new byte[3 * 1024 * 1024], token);
            written = output.CanSeek ? output.Length : 3 * 1024 * 1024;
            if (how == "throw")
            {
                throw new DatabaseCopyException("The copy broke off.");
            }

            // "swallowed" returns as if all was well.
            await stopping.CancelAsync();
            if (how == Cancelled)
            {
                token.ThrowIfCancellationRequested();
            }
        };

        var run = await job.RunAsync(JobHarness.Config(), stopping.Token);

        written.ShouldBeGreaterThan(1024 * 1024);
        run.State.ShouldBe(BackupRunState.Failed);
        run.DatabaseObjectKey.ShouldBeNull();
        job.Destination.Puts.ShouldBeEmpty();
        job.Temp.GetFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Run_WhenItFails_ShouldLeaveNoTemporaryFileAndNoSecretInLogs()
    {
        var source = new JobSource(Archived, "a")
        {
            Open = _ => throw new InvalidOperationException("Password=hunter2"),
        };
        using var job = new JobHarness { Files = source, Folders = [new BackupFolder("keys", _folder.FullName)] };
        var config = JobHarness.Config(files: true);

        var run = await job.RunAsync(config);

        run.Error.ShouldBe("Copying the files failed (InvalidOperationException).");
        job.Temp.GetFiles().ShouldBeEmpty();
        job.Logs.All.ShouldContain("System.InvalidOperationException");
        job.Logs.All.ShouldNotContain("hunter2");
        job.Logs.All.ShouldNotContain("secret-key-value");
        job.Logs.All.ShouldNotContain(JobHarness.Passphrase);
    }

    // Says it is longer than what it gives.
    private sealed class Shrunk(byte[] content) : MemoryStream(content)
    {
        public override long Length => base.Length + 10;
    }

    private sealed class Unseekable(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }
}
