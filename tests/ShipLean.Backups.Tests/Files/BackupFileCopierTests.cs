using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Files;

[TestFixture]
public class BackupFileCopierTests
{
    private const string Prefix = "backups/";
    private const string Passphrase = "correct horse";

    private static readonly BackupFileRules Plain = new(FileCopyMode.OneObjectPerFile, removeUnusedGenerations: true);
    private static readonly BackupFileRules KeepOld = new(FileCopyMode.OneObjectPerFile, newPassphrase: NewPassphraseRule.KeepOldCopies);
    private static readonly BackupFileRules Versioned = new(FileCopyMode.OneObjectPerFile, versioned: true, removeUnusedGenerations: true);
    private static readonly BackupFileRules VersionedKeepOld =
        new(FileCopyMode.OneObjectPerFile, versioned: true, newPassphrase: NewPassphraseRule.KeepOldCopies);

    private readonly PassThroughBackupCipher _cipher = new();
    private string _folder = null!;
    private InMemoryBackupDestination _bucket = null!;
    private ScriptedDestination _destination = null!;

    [SetUp]
    public void CreateDoubles()
    {
        _folder = Directory.CreateTempSubdirectory("backups-copier-tests-").FullName;
        _bucket = new InMemoryBackupDestination();
        _destination = new ScriptedDestination(_bucket);
    }

    [TearDown]
    public async Task RemoveFolder()
    {
        await _destination.DisposeAsync();
        await _bucket.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public async Task Copy_WhenNothingCopied_ShouldCopyAll()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "attachments/a", "alpha", "text/plain");
        await PutAsync(files, "attachments/b", "bravo!", "image/png");
        await PutAsync(files, "avatars/u/c", "charlie", "image/webp");

        var result = await CopyAsync(files, 1);

        result.Copied.ShouldBe(3);
        var stored = await StoredAsync();
        stored.Select(o => o.Key).ShouldBe(
            new[] { "attachments/a", "attachments/b", "avatars/u/c" }.Select(k => Name(1, k)).Order(StringComparer.Ordinal));
        result.Bytes.ShouldBe(stored.Sum(o => o.Size));
    }

    [Test]
    public async Task Copy_WhenRunTwice_ShouldCopyOnlyNew()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "attachments/a", "alpha");
        await PutAsync(files, "attachments/b", "bravo");
        (await CopyAsync(files, 1)).Copied.ShouldBe(2);

        var again = await CopyAsync(files, 1);
        again.ShouldBe(new FileCopyResult(0, 0, 0, 0));

        await PutAsync(files, "attachments/c", "charlie");
        (await CopyAsync(files, 1)).Copied.ShouldBe(1);
    }

    [Test]
    public async Task Copy_WhenRunTwice_ShouldNotCheckEachKey()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "attachments/a", "alpha");
        await PutAsync(files, "attachments/b", "bravo");
        await CopyAsync(files, 1);
        var counting = new ScriptedDestination(_bucket);

        var again = await CopyAsync(files, 1, counting);

        again.ShouldBe(new FileCopyResult(0, 0, 0, 0));
        counting.ExistsCalls.ShouldBe(0);
        counting.ListCalls.ShouldBe(1);
    }

    [Test]
    public async Task Copy_WhenGenerationChanges_ShouldCopyAllAgain()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "attachments/a", "alpha");
        await PutAsync(files, "attachments/b", "bravo");
        await CopyAsync(files, 1);

        var next = await CopyAsync(files, 2);

        next.Copied.ShouldBe(2);
        (await _bucket.ExistsAsync(Name(2, "attachments/a"), CancellationToken.None)).ShouldBeTrue();
    }

    [Test]
    public async Task Copy_WhenListedFileMissing_ShouldThrowNamingKey()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "attachments/a", "alpha");
        var listing = new ScriptedFiles(files) { Listed = [new("attachments/a"), new("attachments/gone")] };

        var thrown = await Should.ThrowAsync<BackupFileUnreadableException>(() => CopyAsync(listing, 1));

        thrown.Key.ShouldBe("attachments/gone");
        thrown.Message.ShouldBe("File 'attachments/gone' is listed but can't be read.");
    }

    [Test]
    public async Task Copy_WhenDestinationFails_ShouldThrow()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "attachments/a", "alpha");
        _bucket.Fail(BackupProbeResult.WriteStep);

        await Should.ThrowAsync<BackupDestinationException>(() => CopyAsync(files, 1));
    }

    [Test]
    public async Task Copy_WhenDone_ShouldLeaveNoTempFiles()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "attachments/a", "alpha");
        await PutAsync(files, "attachments/b", "bravo");
        await CopyAsync(files, 1);
        Directory.GetFiles(_folder).ShouldBeEmpty();

        _bucket.Fail(BackupProbeResult.WriteStep);
        await Should.ThrowAsync<BackupDestinationException>(() => CopyAsync(files, 2));

        Directory.GetFiles(_folder).ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenCopied_ShouldKeepContentType()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "attachments/a", "alpha content", "image/svg+xml");

        await CopyAsync(files, 1);

        var (file, contentType, text) = await ReadCopyAsync(Name(1, "attachments/a"));
        file.ShouldBe(new BackupFile("attachments/a"));
        contentType.ShouldBe("image/svg+xml");
        text.ShouldBe("alpha content");
    }

    [Test]
    public async Task Copy_WhenPassphraseChangedAndOldCopiesKept_ShouldCopyOnlyNewFiles()
    {
        var files = new InMemoryBackupFiles(KeepOld);
        await PutAsync(files, "a", "alpha");
        await CopyAsync(files, 1);
        await PutAsync(files, "b", "bravo");

        var next = await CopyAsync(files, 2);

        next.Copied.ShouldBe(1);
        (await KeysAsync()).ShouldBe([Name(1, "a"), Name(2, "b")]);
    }

    [Test]
    public async Task Copy_WhenPassphraseChangedAndCopyAgain_ShouldCopyEverythingIntoTheNewGeneration()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "a", "alpha");
        await CopyAsync(files, 1);
        await PutAsync(files, "b", "bravo");

        var next = await CopyAsync(files, 2);

        next.Copied.ShouldBe(2);
        (await KeysAsync()).ShouldBe([Name(1, "a"), Name(2, "a"), Name(2, "b")]);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Copy_WhenAFileWasReplaced_ShouldUploadTheNewOneThenDeleteTheOld(bool keepOld)
    {
        var files = new InMemoryBackupFiles(keepOld ? VersionedKeepOld : Versioned);
        await PutAsync(files, "a", "old");
        await CopyAsync(files, 1);
        await PutAsync(files, "a", "new");
        _destination.Forget();

        var result = await CopyAsync(files, 1);

        (result.Copied, result.Removed).ShouldBe((1, 1));
        _destination.Writes.ShouldBe([$"put {Name(1, "a", 2)}", $"delete {Name(1, "a", 1)}"]);
        (await KeysAsync()).ShouldBe([Name(1, "a", 2)]);
    }

    [Test]
    public async Task Copy_WhenTheUploadOfAReplacedFileFails_ShouldDeleteNothing()
    {
        var files = new InMemoryBackupFiles(Versioned);
        await PutAsync(files, "a", "old");
        await CopyAsync(files, 1);
        await PutAsync(files, "a", "new");
        _destination.Forget();
        _bucket.Fail(BackupProbeResult.WriteStep);

        await Should.ThrowAsync<BackupDestinationException>(() => CopyAsync(files, 1));

        _destination.Writes.ShouldBe([$"put {Name(1, "a", 2)}"]);
        (await KeysAsync()).ShouldBe([Name(1, "a", 1)]);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Copy_WhenAnUploadedCopyIsNotThere_ShouldFailAndDeleteNoOlderVersion(bool keepOld)
    {
        var files = new InMemoryBackupFiles(keepOld ? VersionedKeepOld : Versioned);
        await PutAsync(files, "a", "old");
        await PutAsync(files, "b", "old");
        await CopyAsync(files, 1);
        await PutAsync(files, "a", "new");
        await PutAsync(files, "b", "new");
        _destination.LosesPutsOf.Add(Name(1, "b", 4));

        var thrown = await Should.ThrowAsync<BackupDestinationException>(() => CopyAsync(files, 1));

        thrown.Message.ShouldContain(Name(1, "b", 4));
        (await KeysAsync()).ShouldBe([Name(1, "a", 1), Name(1, "b", 2), Name(1, "a", 3)]);
        _destination.LosesPutsOf.Clear();
        await CopyAsync(files, 1);
        (await KeysAsync()).ShouldBe([Name(1, "a", 3), Name(1, "b", 4)]);
    }

    [Test]
    public async Task Copy_WhenACopyWithoutVersionsIsNotThere_ShouldFail()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "a", "alpha");
        _destination.LosesPutsOf.Add(Name(1, "a"));

        await Should.ThrowAsync<BackupDestinationException>(() => CopyAsync(files, 1));
    }

    [Test]
    public async Task Copy_WhenReplacedAndOldCopiesKept_ShouldDeleteOlderVersionsInEveryGeneration()
    {
        var files = new InMemoryBackupFiles(VersionedKeepOld);
        await PutAsync(files, "a", "old");
        await CopyAsync(files, 1);
        await PutAsync(files, "a", "new");

        await CopyAsync(files, 2);

        (await KeysAsync()).ShouldBe([Name(2, "a", 2)]);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Copy_WhenAFileWasDeleted_ShouldRemoveItsCopiesInEveryGeneration(bool versioned)
    {
        var files = new InMemoryBackupFiles(versioned ? Versioned : Plain);
        await PutAsync(files, "a", "alpha");
        await PutAsync(files, "ab", "longer");
        await CopyAsync(files, 1);
        await CopyAsync(files, 2);
        files.Delete("a");

        var result = await CopyAsync(files, 2);

        result.Removed.ShouldBe(2);
        var version = versioned ? 2 : 0;
        (await KeysAsync()).ShouldBe([Name(1, "ab", version), Name(2, "ab", version)]);
    }

    [Test]
    public async Task Copy_WhenADeletedFileHasACopyInTheOtherLayout_ShouldRemoveItToo()
    {
        var before = new InMemoryBackupFiles(Plain);
        await PutAsync(before, "a", "alpha");
        await CopyAsync(before, 1);
        var after = new InMemoryBackupFiles(Versioned);
        after.Delete("a");

        var result = await CopyAsync(after, 1);

        result.Removed.ShouldBe(1);
        (await KeysAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenAnUnreadableFileFailsTheRun_ShouldStillHaveRemovedTheDeletedOnes()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "a", "alpha");
        await CopyAsync(files, 1);
        files.Delete("a");
        await PutAsync(files, "b", "bravo");
        files.MakeUnreadable("b");

        await Should.ThrowAsync<BackupFileUnreadableException>(() => CopyAsync(files, 1));

        (await KeysAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenAFileIsReplacedAfterTheListing_ShouldNameTheCopyByWhatItHolds()
    {
        var files = new InMemoryBackupFiles(Versioned);
        await PutAsync(files, "a", "old");
        await CopyAsync(files, 1);
        await PutAsync(files, "a", "listed");
        var listing = new ScriptedFiles(files) { BeforeOpen = _ => PutAsync(files, "a", "opened") };

        await CopyAsync(listing, 1);

        (await KeysAsync()).ShouldBe([Name(1, "a", 3)]);
        var (file, _, text) = await ReadCopyAsync(Name(1, "a", 3));
        file.ShouldBe(new BackupFile("a", Version(3)));
        text.ShouldBe("opened");
    }

    [Test]
    public async Task Copy_WhenAFileIsDeletedAfterTheListing_ShouldKeepTheCopyItHas()
    {
        var files = new InMemoryBackupFiles(new BackupFileRules(
            FileCopyMode.OneObjectPerFile, versioned: true, unreadable: UnreadableFileRule.CountAndContinue));
        await PutAsync(files, "a", "old");
        await CopyAsync(files, 1);
        await PutAsync(files, "a", "new");
        var listing = new ScriptedFiles(files)
        {
            BeforeOpen = key =>
            {
                files.Delete(key);
                return Task.CompletedTask;
            },
        };

        var result = await CopyAsync(listing, 1);

        result.ShouldBe(new FileCopyResult(0, 0, 1, 0));
        (await KeysAsync()).ShouldBe([Name(1, "a", 1)]);
    }

    [Test]
    public async Task Copy_WhenReplacedAfterANewPassphrase_ShouldKeepTheOldGenerationsCopy()
    {
        var files = new InMemoryBackupFiles(Versioned);
        await PutAsync(files, "a", "old");
        await CopyAsync(files, 1);
        await PutAsync(files, "a", "new");

        var result = await CopyAsync(files, 2);

        result.Removed.ShouldBe(0);
        (await KeysAsync()).ShouldBe([Name(1, "a", 1), Name(2, "a", 2)]);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Copy_WhenANewerVersionIsThere_ShouldNotDeleteIt(bool listedIsThere)
    {
        var files = new InMemoryBackupFiles(Versioned);
        await PutAsync(files, "a", "one");
        if (listedIsThere)
        {
            await CopyAsync(files, 1);
        }

        await _bucket.PutAsync(Name(1, "a", 9), new MemoryStream([1]), CancellationToken.None);

        var result = await CopyAsync(files, 1);

        result.Removed.ShouldBe(0);
        (await KeysAsync()).ShouldBe([Name(1, "a", 1), Name(1, "a", 9)]);
    }

    [Test]
    public async Task Copy_WhenADeleteFailed_ShouldDeleteOnTheNextRun()
    {
        var files = new InMemoryBackupFiles(Versioned);
        await PutAsync(files, "replaced", "old");
        await PutAsync(files, "deleted", "gone");
        await CopyAsync(files, 1);
        await PutAsync(files, "replaced", "new");
        files.Delete("deleted");
        _destination.FailDeleteOf(Name(1, "replaced", 1));
        _destination.FailDeleteOf(Name(1, "deleted", 2));

        var failed = await CopyAsync(files, 1);

        (failed.Copied, failed.Removed).ShouldBe((1, 0));
        (await KeysAsync()).Count.ShouldBe(3);
        _destination.Recover();

        var next = await CopyAsync(files, 1);

        (next.Copied, next.Removed).ShouldBe((0, 2));
        (await KeysAsync()).ShouldBe([Name(1, "replaced", 3)]);
    }

    [Test]
    public async Task Copy_WhenADeletedKeyIsUsedAgain_ShouldKeepItsCopy()
    {
        var files = new InMemoryBackupFiles(Versioned);
        await PutAsync(files, "a", "first");
        await CopyAsync(files, 1);
        files.Delete("a");
        await PutAsync(files, "a", "second");
        await CopyAsync(files, 1);
        _destination.Forget();

        var again = await CopyAsync(files, 1);

        again.ShouldBe(new FileCopyResult(0, 0, 0, 0));
        _destination.Writes.ShouldBeEmpty();
        (await KeysAsync()).ShouldBe([Name(1, "a", 2)]);
    }

    [Test]
    public async Task Copy_WhenADeletedKeyIsPutBackBetweenTheListings_ShouldKeepItsCopy()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "a", "alpha");
        await CopyAsync(files, 1);
        files.Delete("a");
        var listing = new ScriptedFiles(files) { BetweenListings = () => PutAsync(files, "a", "back") };

        var result = await CopyAsync(listing, 1);

        result.Removed.ShouldBe(0);
        (await KeysAsync()).ShouldBe([Name(1, "a")]);
    }

    // Another run's work: what the bucket gains after this run listed it is not this run's to delete.
    [Test]
    public async Task Copy_WhenACopyAppearsWhileTheSourceIsRead_ShouldKeepIt()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "a", "alpha");
        files.Delete("a");
        var listing = new ScriptedFiles(files) { BetweenListings = () => PutObjectsAsync([Name(1, "a")]) };

        var result = await CopyAsync(listing, 1);

        result.Removed.ShouldBe(0);
        (await KeysAsync()).ShouldBe([Name(1, "a")]);
    }

    [Test]
    public async Task Copy_WhenAKeyIsOnlyMissing_ShouldKeepItsCopy()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "a", "alpha");
        await PutAsync(files, "b", "bravo");
        await CopyAsync(files, 1);

        var result = await CopyAsync(new ScriptedFiles(files) { Listed = [new("b")] }, 1);
        var empty = await CopyAsync(new InMemoryBackupFiles(Plain), 1);

        result.Removed.ShouldBe(0);
        empty.ShouldBe(new FileCopyResult(0, 0, 0, 0));
        (await KeysAsync()).ShouldBe([Name(1, "a"), Name(1, "b")]);
    }

    [Test]
    public async Task Copy_WhenAKeyIsListedTwice_ShouldCopyItOnceAsItsLatestVersion()
    {
        var files = new InMemoryBackupFiles(Versioned);
        await PutAsync(files, "a", "one");
        await CopyAsync(files, 1);
        await PutAsync(files, "a", "two");
        var listing = new ScriptedFiles(files) { Listed = [new("a", Version(1)), new("a", Version(2))] };

        var result = await CopyAsync(listing, 1);

        result.Copied.ShouldBe(1);
        (await KeysAsync()).ShouldBe([Name(1, "a", 2)]);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Copy_WhenNothingIsDeleted_ShouldListOnlyWhatCounts(bool versioned, bool keepOld)
    {
        var files = new InMemoryBackupFiles(Rules(versioned, keepOld));
        await PutAsync(files, "a", "alpha");
        await CopyAsync(files, 1);
        _destination.Forget();

        await CopyAsync(files, 1);

        var layout = $"{Prefix}{(versioned ? "versioned" : "attachments")}/";
        _destination.Listed.ShouldBe([keepOld ? layout : $"{layout}g1/"]);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Copy_WhenAKeyIsDeleted_ShouldListTheOtherGenerationsAndLayoutToo(bool versioned, bool keepOld)
    {
        var files = new InMemoryBackupFiles(Rules(versioned, keepOld));
        files.Delete("a");

        await CopyAsync(files, 1);

        var layout = $"{Prefix}{(versioned ? "versioned" : "attachments")}/";
        var other = $"{Prefix}{(versioned ? "attachments" : "versioned")}/";
        _destination.Listed.ShouldBe(keepOld ? [layout, other] : [$"{layout}g1/", layout, other]);
    }

    // Generation 1 is not to be taken for the start of generation 10.
    [Test]
    public async Task Copy_WhenOnlyAGenerationWithALongerNumberHoldsTheFile_ShouldCopyIt()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "a", "alpha");
        await CopyAsync(files, 10);

        var result = await CopyAsync(files, 1);

        result.Copied.ShouldBe(1);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Copy_WhenANewFileIsListedTwice_ShouldCopyItOnce(bool versioned)
    {
        var files = new InMemoryBackupFiles(versioned ? Versioned : Plain);
        await PutAsync(files, "a", "one");
        await PutAsync(files, "a", "two");
        var version = versioned ? Version(2) : null;
        var older = versioned ? Version(1) : null;
        var listing = new ScriptedFiles(files) { Listed = [new("a", version), new("a", older)] };

        var result = await CopyAsync(listing, 1);

        result.Copied.ShouldBe(1);
        (await KeysAsync()).ShouldBe([Name(1, "a", versioned ? 2 : 0)]);
    }

    // An invalid version counts as not fitting too, and nothing is read from the file.
    [TestCase(false, "1")]
    [TestCase(true, null)]
    [TestCase(true, "not-a-version")]
    public async Task Copy_WhenTheListedVersionDoesNotFitTheRules_ShouldThrowWithoutOpeningTheFile(bool versioned, string? listed)
    {
        var files = new InMemoryBackupFiles(versioned ? Versioned : Plain);
        await PutAsync(files, "a", "alpha");
        var opened = 0;
        var listing = new ScriptedFiles(files)
        {
            Listed = [new("a", listed)],
            BeforeOpen = _ =>
            {
                opened++;
                return Task.CompletedTask;
            },
        };

        await Should.ThrowAsync<InvalidOperationException>(() => CopyAsync(listing, 1));

        opened.ShouldBe(0);
        _destination.Writes.ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenTheTemporaryFileCannotBeCreated_ShouldStillDisposeTheContent()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "a", "alpha");
        using var content = new MemoryStream([1]);
        var listing = new ScriptedFiles(files) { Opened = new BackupFileContent(content, "text/plain") };
        _folder = Path.Combine(_folder, "missing");

        await Should.ThrowAsync<DirectoryNotFoundException>(() => CopyAsync(listing, 1));
        _folder = Path.GetDirectoryName(_folder)!;

        content.CanRead.ShouldBeFalse();
    }

    [Test]
    public async Task Copy_WhenAFileIsUnreadable_ShouldFailOrCount(
        [Values] UnreadableFileRule rule)
    {
        var files = new InMemoryBackupFiles(new BackupFileRules(FileCopyMode.OneObjectPerFile, versioned: true, unreadable: rule));
        await PutAsync(files, "a", "old");
        await CopyAsync(files, 1);
        await PutAsync(files, "a", "new");
        files.MakeUnreadable("a");
        await PutAsync(files, "b", "bravo");
        FileCopyResult? result = null;
        Exception? thrown = null;

        try
        {
            result = await CopyAsync(files, 1);
        }
        catch (BackupFileUnreadableException exception)
        {
            thrown = exception;
        }

        (thrown is not null).ShouldBe(rule == UnreadableFileRule.FailRun);
        (result?.Missing, result?.Copied).ShouldBe(rule == UnreadableFileRule.FailRun ? (null, null) : (1, 1));
        (await KeysAsync()).ShouldContain(Name(1, "a", 1));
    }

    // The listed version fits; the one that comes with the bytes does not.
    [TestCase(false, "1")]
    [TestCase(true, null)]
    public async Task Copy_WhenTheOpenedVersionDoesNotFitTheRules_ShouldThrowAndWriteNothing(bool versioned, string? opened)
    {
        var files = new InMemoryBackupFiles(versioned ? Versioned : Plain);
        await PutAsync(files, "a", "alpha");
        using var content = new MemoryStream([1]);
        var listing = new ScriptedFiles(files) { Opened = new BackupFileContent(content, "text/plain", opened) };

        await Should.ThrowAsync<InvalidOperationException>(() => CopyAsync(listing, 1));

        _destination.Writes.ShouldBeEmpty();
        content.CanRead.ShouldBeFalse();
    }

    [Test]
    public async Task Copy_WhenCancelledBetweenDeletes_ShouldStop()
    {
        var files = new InMemoryBackupFiles(Plain);
        await PutAsync(files, "a", "alpha");
        await PutAsync(files, "b", "bravo");
        await CopyAsync(files, 1);
        files.Delete("a");
        files.Delete("b");
        using var cancel = new CancellationTokenSource();
        _destination.Deleting = _ => cancel.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => Copier(files).CopyAsync(_destination, Prefix, 1, Passphrase, cancel.Token));

        (await KeysAsync()).ShouldBe([Name(1, "b")]);
    }

    [Test]
    public async Task Copy_WhenNoFileSourceIsRegistered_ShouldDoNothing()
    {
        await _bucket.PutAsync(Name(1, "a"), new MemoryStream([1]), CancellationToken.None);
        var copier = Copier(null);

        var result = await copier.CopyAsync(_destination, Prefix, 2, Passphrase, CancellationToken.None);
        var removed = await copier.RemoveUnusedGenerationsAsync(_destination, Prefix, 2, new HashSet<int>(), CancellationToken.None);

        result.ShouldBe(new FileCopyResult(0, 0, 0, 0));
        removed.ShouldBe(0);
        (await KeysAsync()).ShouldBe([Name(1, "a")]);
    }

    [Test]
    public async Task RemoveUnused_WhenADumpStillNeedsAGeneration_ShouldKeepIt()
    {
        string[] all = [Name(1, "a"), Name(2, "a"), Name(2, "a", 1), Name(3, "a"), Name(4, "a"), Name(1, "a", 1)];
        await PutObjectsAsync(all);

        var removed = await RemoveUnusedAsync(Plain, 3, 2);

        removed.ShouldBe(2);
        (await KeysAsync()).ShouldBe(new[] { Name(2, "a"), Name(2, "a", 1), Name(3, "a"), Name(4, "a") }.Order(StringComparer.Ordinal));
    }

    [Test]
    public async Task RemoveUnused_WhenANameIsForeign_ShouldLeaveIt()
    {
        string[] foreign =
        [
            $"{Prefix}attachments/g1/a",
            $"{Prefix}attachments/g01/a.slbk",
            $"{Prefix}attachments/gx/a.slbk",
            $"{Prefix}attachments/notes.slbk",
            $"{Prefix}versioned/g1/a.slbk",
            $"{Prefix}database/shiplean-20261024T120000Z-0123abcd-g1.dump.slbk",
            "attachments/g1/a.slbk",
        ];
        await PutObjectsAsync([.. foreign, Name(1, "a")]);

        var removed = await RemoveUnusedAsync(Plain, 5);

        removed.ShouldBe(1);
        (await KeysAsync()).ShouldBe(foreign.Order(StringComparer.Ordinal));
    }

    [Test]
    public async Task RemoveUnused_WhenTheRulesDoNotAskForIt_ShouldDeleteNothing()
    {
        await PutObjectsAsync([Name(1, "a")]);

        var removed = await RemoveUnusedAsync(KeepOld, 5);

        removed.ShouldBe(0);
        (await KeysAsync()).ShouldBe([Name(1, "a")]);
    }

    [Test]
    public async Task RemoveUnused_WhenADeleteFails_ShouldGoOnAndCountWhatWent()
    {
        await PutObjectsAsync([Name(1, "a"), Name(1, "b")]);
        _destination.FailDeleteOf(Name(1, "a"));

        var removed = await RemoveUnusedAsync(Plain, 2);

        removed.ShouldBe(1);
        (await KeysAsync()).ShouldBe([Name(1, "a")]);
    }

    private static BackupFileRules Rules(bool versioned, bool keepOld) => new(
        FileCopyMode.OneObjectPerFile, versioned, keepOld ? NewPassphraseRule.KeepOldCopies : NewPassphraseRule.CopyAgain);

    private static string Version(int number) => number.ToString("D19", System.Globalization.CultureInfo.InvariantCulture);

    // Version 0 is the unversioned name.
    private static string Name(int generation, string key, int version = 0) =>
        BackupObjectNames.File(Prefix, generation, new BackupFile(key, version == 0 ? null : Version(version)));

    private static Task PutAsync(InMemoryBackupFiles files, string key, string text, string contentType = "text/plain") =>
        files.PutAsync(key, new MemoryStream(Encoding.UTF8.GetBytes(text)), contentType, CancellationToken.None);

    private BackupFileCopier Copier(IBackupFileSource? source)
    {
        var options = new BackupsOptions("shiplean", "ShipLean", "SHIPLEAN_BACKUP_");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SHIPLEAN_BACKUP_TEMP"] = _folder })
            .Build();
        var tempFiles = new BackupTempFiles(options, configuration, TimeProvider.System);
        return new BackupFileCopier(_cipher, tempFiles, NullLogger<BackupFileCopier>.Instance, source);
    }

    private Task<FileCopyResult> CopyAsync(IBackupFileSource source, int generation, IBackupDestination? destination = null) =>
        Copier(source).CopyAsync(destination ?? _destination, Prefix, generation, Passphrase, CancellationToken.None);

    private Task<int> RemoveUnusedAsync(BackupFileRules rules, int current, params int[] kept) =>
        Copier(new InMemoryBackupFiles(rules))
            .RemoveUnusedGenerationsAsync(_destination, Prefix, current, kept.ToHashSet(), CancellationToken.None);

    private async Task PutObjectsAsync(IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
        {
            await _bucket.PutAsync(key, new MemoryStream([1]), CancellationToken.None);
        }
    }

    private async Task<IReadOnlyList<BackupObject>> StoredAsync() =>
        await _bucket.ListAsync("", CancellationToken.None).ToListAsync();

    private async Task<IReadOnlyList<string>> KeysAsync() => (await StoredAsync()).Select(o => o.Key).ToList();

    private async Task<(BackupFile File, string ContentType, string Text)> ReadCopyAsync(string objectKey)
    {
        using var encrypted = new MemoryStream(_bucket.Read(objectKey));
        using var plain = new MemoryStream();
        await _cipher.DecryptAsync(encrypted, plain, Passphrase, CancellationToken.None);
        plain.Position = 0;
        var (file, contentType, content) = await BackupFileEnvelope.ReadAsync(plain);
        using var reader = new StreamReader(content, Encoding.UTF8);
        return (file, contentType, await reader.ReadToEndAsync());
    }
}
