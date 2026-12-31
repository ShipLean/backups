using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ShipLean.Backups.Destinations.Folder;
using ShipLean.Backups.Registration;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Destinations.Folder;

[TestFixture]
public class FolderBackupDestinationTests
{
    private static readonly BackupsOptions Options = new("my-app", "My App", "MYAPP_BACKUP_");

    private string _base = null!;
    private string _root = null!;
    private string _outside = null!;
    private FakeTimeProvider _clock = null!;
    private FolderBackupDestination _destination = null!;

    [SetUp]
    public void CreateFolders()
    {
        _base = Directory.CreateTempSubdirectory("backups-folder-").FullName;
        _root = Directory.CreateDirectory(Path.Join(_base, "root")).FullName;
        _outside = Directory.CreateDirectory(Path.Join(_base, "outside")).FullName;
        _clock = new FakeTimeProvider();
        _destination = new FolderBackupDestination(new FolderDestinationConfig(_root), Options, _clock);
    }

    [TearDown]
    public async Task DeleteFolders()
    {
        await _destination.DisposeAsync();
        if (!OperatingSystem.IsWindows())
        {
            MakeUsable(_base);
        }

        Directory.Delete(_base, recursive: true);
    }

    [Test]
    public async Task Put_WhenRootMissing_ShouldFailAndCreateNothing()
    {
        Directory.Delete(_root);

        var error = await Should.ThrowAsync<BackupDestinationException>(() => PutAsync("database/a.slbk"));

        error.Message.ShouldContain("doesn't exist and may not be mounted");
        error.Message.ShouldContain(_root);
        Directory.Exists(_root).ShouldBeFalse();
        Directory.EnumerateFileSystemEntries(_base).ShouldBe([_outside]);
    }

    [TestCase("exists")]
    [TestCase("delete")]
    [TestCase("list")]
    public async Task Every_WhenRootMissing_ShouldFailRatherThanSayNothingIsThere(string call)
    {
        Directory.Delete(_root);

        var error = await Should.ThrowAsync<BackupDestinationException>(() => CallAsync(call, "database/a.slbk"));

        error.Message.ShouldContain("may not be mounted");
    }

    [Test]
    public async Task Put_WhenRootDisappearsBetweenCalls_ShouldFailAndCreateNothing()
    {
        await PutAsync("database/a.slbk");
        Directory.Delete(_root, recursive: true);

        await Should.ThrowAsync<BackupDestinationException>(() => PutAsync("database/b.slbk"));

        Directory.Exists(_root).ShouldBeFalse();
    }

    [Test]
    public async Task Put_WhenRootDisappearsWhileWriting_ShouldFailAndCreateNothing()
    {
        await Should.ThrowAsync<BackupDestinationException>(() => _destination.PutAsync(
            "database/a.slbk", new InterruptedStream(() => Directory.Delete(_root, recursive: true)), CancellationToken.None));

        Directory.Exists(_root).ShouldBeFalse();
    }

    [Test]
    public async Task Put_WhenTheStreamBreaks_ShouldKeepTheOldFileAndLeaveNoPartial()
    {
        await PutAsync("database/a.slbk", "old");
        var partials = Array.Empty<string>();

        await Should.ThrowAsync<BackupDestinationException>(() => _destination.PutAsync(
            "database/a.slbk",
            new InterruptedStream(() =>
            {
                partials = Directory.GetFiles(Path.Join(_root, "database"), "*.partial");
                throw new IOException("broken");
            }),
            CancellationToken.None));

        partials.Length.ShouldBe(1);
        (await File.ReadAllTextAsync(Path.Join(_root, "database", "a.slbk"))).ShouldBe("old");
        Directory.GetFiles(Path.Join(_root, "database")).ShouldBe([Path.Join(_root, "database", "a.slbk")]);
    }

    [Test]
    public async Task Put_WhenCancelledWhileWriting_ShouldLeaveNothing()
    {
        using var cancellation = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(
            () => _destination.PutAsync("a.slbk", new InterruptedStream(cancellation.Cancel), cancellation.Token));

        Directory.EnumerateFileSystemEntries(_root).ShouldBeEmpty();
    }

    [Test]
    public async Task List_WhenAPartialFileIsThere_ShouldNotShowIt()
    {
        await PutAsync("a.slbk");
        var partial = $"b.slbk.{Guid.NewGuid():N}.partial";
        Leftover(_root, partial, TimeSpan.Zero);

        (await ListAsync("")).ShouldBe(["a.slbk"]);
        (await _destination.ExistsAsync(partial, CancellationToken.None)).ShouldBeFalse();
        await _destination.DeleteAsync(partial, CancellationToken.None);
        File.Exists(Path.Join(_root, partial)).ShouldBeTrue();
    }

    [TestCase("put")]
    [TestCase("list")]
    public async Task Leftovers_WhenOlderThanADay_ShouldBeRemovedUnlessStillHeld(string call)
    {
        var folder = Directory.CreateDirectory(Path.Join(_root, "database")).FullName;
        var abandoned = Leftover(folder, $"a.slbk.{Guid.NewGuid():N}.partial", TimeSpan.FromDays(2));
        var recent = Leftover(folder, $"b.slbk.{Guid.NewGuid():N}.partial", TimeSpan.FromHours(1));
        var held = Leftover(folder, $"c.slbk.{Guid.NewGuid():N}.partial", TimeSpan.FromDays(2));
        var notOurs = Leftover(folder, "download.partial", TimeSpan.FromDays(2));
        await using var writer = new FileStream(held, FileMode.Open, FileAccess.Write, FileShare.None);

        await (call == "put" ? PutAsync("database/d.slbk") : ListAsync("database/"));

        File.Exists(abandoned).ShouldBeFalse();
        File.Exists(recent).ShouldBeTrue();
        File.Exists(held).ShouldBeTrue();
        File.Exists(notOurs).ShouldBeTrue();
    }

    [Test]
    public async Task Leftovers_WhenAWriteIsStillGoingOn_ShouldStayHoweverOldItLooks()
    {
        using var content = new GatedStream();
        var write = _destination.PutAsync("a.slbk", content, CancellationToken.None);
        // A write that fails never pauses: wait for either, so that it fails the test and doesn't hang it.
        if (await Task.WhenAny(content.Paused, write) == write)
        {
            await write;
        }

        var partial = Directory.GetFiles(_root).Single();
        File.SetLastWriteTimeUtc(partial, _clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(2));
        await using var other = new FolderBackupDestination(new FolderDestinationConfig(_root), Options, _clock);

        await other.PutAsync("b.slbk", new MemoryStream([1]), CancellationToken.None);
        var kept = File.Exists(partial);
        content.Release();
        await write;

        kept.ShouldBeTrue();
        (await ListAsync("")).Order().ShouldBe(["a.slbk", "b.slbk"]);
    }

    [TestCase("put")]
    [TestCase("exists")]
    [TestCase("list")]
    [TestCase("delete")]
    public async Task Every_WhenALinkLeadsOutside_ShouldRefuse(string call)
    {
        await File.WriteAllTextAsync(Path.Join(_outside, "a.slbk"), "theirs");
        Directory.CreateSymbolicLink(Path.Join(_root, "out"), _outside);

        var error = await Should.ThrowAsync<BackupDestinationException>(() => CallAsync(call, "out/a.slbk"));

        error.Message.ShouldContain("symbolic link");
        (await File.ReadAllTextAsync(Path.Join(_outside, "a.slbk"))).ShouldBe("theirs");
        Directory.EnumerateFileSystemEntries(_outside).Count().ShouldBe(1);
    }

    [TestCase("put")]
    [TestCase("exists")]
    [TestCase("list")]
    [TestCase("delete")]
    public async Task Every_WhenTheKeyIsALinkToAFileOutside_ShouldRefuse(string call)
    {
        var theirs = Path.Join(_outside, "theirs");
        await File.WriteAllTextAsync(theirs, "theirs");
        File.CreateSymbolicLink(Path.Join(_root, "a.slbk"), theirs);

        await Should.ThrowAsync<BackupDestinationException>(() => CallAsync(call, "a.slbk"));

        (await File.ReadAllTextAsync(theirs)).ShouldBe("theirs");
        File.Exists(Path.Join(_root, "a.slbk")).ShouldBeTrue();
    }

    [Test]
    public async Task List_WhenALinkIsOutsideThePrefix_ShouldListWhatIsAskedFor()
    {
        Directory.CreateSymbolicLink(Path.Join(_root, "out"), _outside);
        await PutAsync("database/a.slbk");

        (await ListAsync("database/")).ShouldBe(["database/a.slbk"]);
    }

    [Test]
    public async Task Put_WhenTheRootItselfIsALink_ShouldWork()
    {
        var link = Path.Join(_base, "link");
        Directory.CreateSymbolicLink(link, _root);
        await using var destination = new FolderBackupDestination(new FolderDestinationConfig(link), Options, _clock);

        await destination.PutAsync("database/a.slbk", new MemoryStream([1]), CancellationToken.None);

        File.Exists(Path.Join(_root, "database", "a.slbk")).ShouldBeTrue();
    }

    [TestCase("put")]
    [TestCase("exists")]
    [TestCase("delete")]
    [TestCase("list")]
    public async Task Every_WhenTheRootIsALinkThatLeadsNowhere_ShouldFail(string call)
    {
        Directory.Delete(_root);
        Directory.CreateSymbolicLink(_root, Path.Join(_base, "gone"));

        var error = await Should.ThrowAsync<BackupDestinationException>(() => CallAsync(call, "database/a.slbk"));

        error.Message.ShouldContain("may not be mounted");
        Directory.Exists(Path.Join(_base, "gone")).ShouldBeFalse();
        File.Delete(_root);
    }

    [TestCase("../outside/a")]
    [TestCase("a/../../outside/a")]
    [TestCase("/etc/a")]
    [TestCase("a//b")]
    [TestCase("a\\b")]
    public async Task Every_WhenTheKeyIsNotAKey_ShouldRefuse(string key)
    {
        foreach (var call in new[] { "put", "exists", "delete" })
        {
            await Should.ThrowAsync<BackupDestinationException>(() => CallAsync(call, key));
        }

        Directory.EnumerateFileSystemEntries(_base, "*", SearchOption.AllDirectories).Order().ShouldBe([_outside, _root]);
    }

    [TestCase("../")]
    [TestCase("a/../")]
    [TestCase("/")]
    public async Task List_WhenThePrefixLeadsElsewhere_ShouldRefuse(string prefix)
    {
        await Should.ThrowAsync<BackupDestinationException>(() => ListAsync(prefix));
    }

    [Test]
    public async Task Keys_WhenOneIsTheFolderOfAnother_ShouldRefuseTheSecondAndKeepTheFirst()
    {
        await PutAsync("a", "one");
        await PutAsync("b/c", "two");

        await Should.ThrowAsync<BackupDestinationException>(() => PutAsync("a/b"));
        await Should.ThrowAsync<BackupDestinationException>(() => PutAsync("b"));

        (await _destination.ExistsAsync("a/b", CancellationToken.None)).ShouldBeFalse();
        (await _destination.ExistsAsync("b", CancellationToken.None)).ShouldBeFalse();
        await _destination.DeleteAsync("a/b", CancellationToken.None);
        await _destination.DeleteAsync("b", CancellationToken.None);
        (await ListAsync("")).Order().ShouldBe(["a", "b/c"]);
    }

    // On a file system that ignores case the second write is refused; on one that doesn't, both are kept.
    [Test]
    public async Task Keys_WhenTheyDifferOnlyInCase_ShouldNeverTakeOneAnothersFile()
    {
        await PutAsync("g/Name", "upper");

        var refused = false;
        try
        {
            await PutAsync("g/name", "lower");
        }
        catch (BackupDestinationException)
        {
            refused = true;
        }

        (await File.ReadAllTextAsync(Path.Join(_root, "g", "Name"))).ShouldBe("upper");
        (await _destination.ExistsAsync("g/name", CancellationToken.None)).ShouldBe(!refused);
        await _destination.DeleteAsync("g/name", CancellationToken.None);
        (await ListAsync("")).ShouldBe(["g/Name"]);
    }

    [Test]
    public async Task Put_WhenTheNameIsAsLongAsTheFileSystemTakes_ShouldStoreIt()
    {
        var key = new string('é', 127);

        await PutAsync(key);

        (await ListAsync("")).ShouldBe([key]);
    }

    [TestCase("put")]
    [TestCase("exists")]
    [TestCase("delete")]
    public async Task Every_WhenTheNameIsTooLong_ShouldFail(string call)
    {
        await Should.ThrowAsync<BackupDestinationException>(() => CallAsync(call, new string('a', 300)));

        Directory.EnumerateFileSystemEntries(_root).ShouldBeEmpty();
    }

    [Test]
    public async Task Put_WhenTheKeyEndsInPartial_ShouldRefuse()
    {
        await Should.ThrowAsync<BackupDestinationException>(() => PutAsync("a.partial"));
    }

    [Test]
    public async Task Put_WhenItCreatesFilesAndFolders_ShouldMakeThemTheOwnersOnly()
    {
        Assume.That(OperatingSystem.IsWindows(), Is.False, "Unix file modes.");

        await PutAsync("database/a.slbk");

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.Join(_root, "database", "a.slbk")).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(Path.Join(_root, "database"))
                .ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [TestCase("put")]
    [TestCase("exists")]
    [TestCase("delete")]
    [TestCase("list")]
    public async Task Every_WhenAFolderMayNotBeLookedInto_ShouldFailRatherThanSayNothingIsThere(string call)
    {
        await PutAsync("database/a.slbk");
        MakeUnusable(_root, UnixFileMode.None);

        var error = await Should.ThrowAsync<BackupDestinationException>(() => CallAsync(call, "database/a.slbk"));

        error.Message.ShouldContain(nameof(UnauthorizedAccessException));
    }

    [Test]
    public async Task List_WhenAFolderBelowMayNotBeRead_ShouldFailAndNameIt()
    {
        await PutAsync("database/a.slbk");
        await PutAsync("database/sub/b.slbk");
        MakeUnusable(Path.Join(_root, "database", "sub"), UnixFileMode.None);

        var error = await Should.ThrowAsync<BackupDestinationException>(() => ListAsync("database/"));

        error.Message.ShouldContain("no permission for 'database/sub'");
    }

    [Test]
    public async Task Put_WhenReplacing_ShouldLeaveTheOldFilesBytesAlone()
    {
        Assume.That(OperatingSystem.IsWindows(), Is.False, "Needs ln.");
        await PutAsync("a.slbk", "old");
        var other = Path.Join(_base, "other-name");
        using var link = Process.Start("ln", [Path.Join(_root, "a.slbk"), other]);
        await link.WaitForExitAsync();

        await PutAsync("a.slbk", "new");

        (await File.ReadAllTextAsync(other)).ShouldBe("old");
        (await File.ReadAllTextAsync(Path.Join(_root, "a.slbk"))).ShouldBe("new");
    }

    [Test]
    public async Task List_WhileFilesAreWrittenAndDeleted_ShouldNotFail()
    {
        await PutAsync("database/kept.slbk");
        using var done = new CancellationTokenSource();
        var writers = Enumerable.Range(0, 3).Select(writer => Task.Run(async () =>
        {
            var i = 0;
            while (!done.IsCancellationRequested)
            {
                i++;
                await PutAsync($"database/{writer}-{i % 5}.slbk");
                await _destination.DeleteAsync($"database/{writer}-{(i + 2) % 5}.slbk", CancellationToken.None);
            }
        })).ToArray();

        var withoutKept = 0;
        try
        {
            for (var i = 0; i < 1500; i++)
            {
                withoutKept += (await ListAsync("database/")).Contains("database/kept.slbk") ? 0 : 1;
            }
        }
        finally
        {
            await done.CancelAsync();
            await Task.WhenAll(writers);
        }

        withoutKept.ShouldBe(0);
    }

    [TestCase("database/")]
    [TestCase("")]
    public async Task List_WhenTheFolderGoesAwayInTheMiddle_ShouldFail(string prefix)
    {
        var folder = Path.Join(_root, prefix);
        Fill(folder);

        var error = await Should.ThrowAsync<BackupDestinationException>(
            () => ListMeanwhileAsync(prefix, () => Directory.Move(folder, Path.Join(_base, "moved"))));

        error.Message.ShouldContain("may not be mounted");
    }

    [TestCase("database/")]
    [TestCase("")]
    public async Task List_WhenTheRootIsReplacedByAnEmptyFolderInTheMiddle_ShouldFail(string prefix)
    {
        Fill(Path.Join(_root, prefix));

        var error = await Should.ThrowAsync<BackupDestinationException>(() => ListMeanwhileAsync(prefix, () =>
        {
            Directory.Move(_root, Path.Join(_base, "moved"));
            Directory.CreateDirectory(_root);
        }));

        error.Message.ShouldContain("may not be mounted");
    }

    // Nothing that was listed is found gone here: only the look at the root at the end can tell.
    [Test]
    public async Task List_WhenTheRootGoesAfterItsLastFileWasRead_ShouldFail()
    {
        Leftover(_root, $"a.slbk.{Guid.NewGuid():N}.partial", TimeSpan.Zero);

        var error = await Should.ThrowAsync<BackupDestinationException>(
            () => ListMeanwhileAsync("", () => Directory.Move(_root, Path.Join(_base, "moved"))));

        error.Message.ShouldContain("may not be mounted");
    }

    [TestCase("database/")]
    [TestCase("")]
    public async Task List_WhenFilesAreDeletedInTheMiddle_ShouldLeaveThemOut(string prefix)
    {
        var files = Fill(Path.Join(_root, prefix));
        await PutAsync(prefix + "kept.slbk");

        var listed = await ListMeanwhileAsync(prefix, () =>
        {
            foreach (var file in files)
            {
                File.Delete(file);
            }
        });

        listed.ShouldContain(prefix + "kept.slbk");
        listed.Count.ShouldBeLessThan(files.Count + 1);
    }

    [Test]
    public async Task Put_WhenAKeyHasHalfASurrogatePair_ShouldRefuse()
    {
        await Should.ThrowAsync<BackupDestinationException>(() => PutAsync("a\uD800.slbk"));

        Directory.EnumerateFileSystemEntries(_root).ShouldBeEmpty();
    }

    [Test]
    public async Task Put_WhenAKeyHasAWholeSurrogatePair_ShouldStoreIt()
    {
        await PutAsync("a\U0001F600.slbk");

        (await ListAsync("")).ShouldBe(["a\U0001F600.slbk"]);
    }

    [Test]
    public async Task Put_WhenASubfolderMayNotBeWritten_ShouldNameIt()
    {
        await PutAsync("database/a.slbk");
        MakeUnusable(Path.Join(_root, "database"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var error = await Should.ThrowAsync<BackupDestinationException>(() => PutAsync("database/b.slbk"));

        error.Message.ShouldContain("no permission for 'database/b.slbk'");
    }

    [Test]
    public async Task Put_WhenItsFolderGoesAwayWhileWriting_ShouldSayItMayNotBeMounted()
    {
        await PutAsync("database/a.slbk");

        var error = await Should.ThrowAsync<BackupDestinationException>(() => _destination.PutAsync(
            "database/b.slbk",
            new InterruptedStream(() => Directory.Move(Path.Join(_root, "database"), Path.Join(_base, "moved"))),
            CancellationToken.None));

        error.Message.ShouldContain("may not be mounted");
    }

    [Test]
    public async Task Probe_WhenFolderIsReadOnly_ShouldReportWriteStep()
    {
        MakeUnusable(_root, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var result = await _destination.ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeFalse();
        result.Step.ShouldBe(BackupProbeResult.WriteStep);
        result.Message.ShouldContain(_root);
    }

    [Test]
    public async Task Create_WhenRegistered_ShouldGiveAFolderDestination()
    {
        var services = new ServiceCollection().AddSingleton(Options).AddSingleton<TimeProvider>(_clock);
        FolderRegistration.Add(new BackupsBuilder(services, Options));
        await using var provider = new DefaultServiceProviderFactory().CreateServiceProvider(services) as ServiceProvider;

        var made = provider!.GetServices<IBackupDestinationProvider>().Single();
        await using var destination = made.Create(new BackupDestinationConfig("folder", null, new FolderDestinationConfig(_root)));

        made.Provider.ShouldBe(BackupDestinationConfig.FolderProvider);
        destination.ShouldBeOfType<FolderBackupDestination>();
    }

    [TestCase("folder", null)]
    [TestCase("folder", " ")]
    [TestCase("folder", "relative/path")]
    [TestCase("s3", "/tmp")]
    public void Create_WhenTheSettingsAreWrong_ShouldFail(string name, string? path)
    {
        var provider = new FolderBackupDestinationProvider(Options, _clock);
        var config = new BackupDestinationConfig(name, null, path is null ? null : new FolderDestinationConfig(path));

        Should.Throw<BackupDestinationException>(() => provider.Create(config));
    }

    // Each folder before what is in it: one that can't be read can't be gone through.
    private static void MakeUsable(string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            foreach (var inner in new DirectoryInfo(folder).EnumerateDirectories().Where(d => d.LinkTarget is null))
            {
                File.SetUnixFileMode(inner.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                MakeUsable(inner.FullName);
            }
        }
    }

    // Files and partial files mixed, so that the list still has files to look at when it comes to the first partial one.
    private static IReadOnlyList<string> Fill(string folder)
    {
        Directory.CreateDirectory(folder);
        var files = Enumerable.Range(0, 40).Select(i => Path.Join(folder, $"{i}.slbk")).ToArray();
        foreach (var file in files)
        {
            File.WriteAllText(file, "abc");
            File.WriteAllText($"{file}.{Guid.NewGuid():N}.partial", "half");
        }

        return files;
    }

    private async Task<IReadOnlyList<string>> ListMeanwhileAsync(string prefix, Action meanwhile)
    {
        await using var destination = new FolderBackupDestination(
            new FolderDestinationConfig(_root), Options, new HookedClock(meanwhile));
        return await destination.ListAsync(prefix, CancellationToken.None).Select(o => o.Key).ToListAsync();
    }

    private static void MakeUnusable(string folder, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Ignore("Needs Unix file modes and a user they apply to, not root.");
        }
        else
        {
            File.SetUnixFileMode(folder, mode);
        }
    }

    private string Leftover(string folder, string name, TimeSpan age)
    {
        var path = Path.Join(folder, name);
        File.WriteAllText(path, "half");
        File.SetLastWriteTimeUtc(path, _clock.GetUtcNow().UtcDateTime - age);
        return path;
    }

    private Task PutAsync(string key, string content = "abc") =>
        _destination.PutAsync(key, new MemoryStream(Encoding.UTF8.GetBytes(content)), CancellationToken.None);

    private Task CallAsync(string call, string key) => call switch
    {
        "put" => PutAsync(key),
        "exists" => _destination.ExistsAsync(key, CancellationToken.None),
        "delete" => _destination.DeleteAsync(key, CancellationToken.None),
        "list" => ListAsync(key[..(key.LastIndexOf('/') + 1)] is { Length: > 0 } folder ? folder : key),
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, "Unknown call."),
    };

    private async Task<IReadOnlyList<string>> ListAsync(string prefix) =>
        await _destination.ListAsync(prefix, CancellationToken.None).Select(o => o.Key).ToListAsync();
}
