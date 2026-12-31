using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace ShipLean.Backups.Tests.Names;

[TestFixture]
public class BackupTempFilesTests
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

    private string _folder = null!;
    private BackupTempFiles _files = null!;

    [SetUp]
    public void CreateFolder()
    {
        _folder = Directory.CreateTempSubdirectory("backups-temp-tests-").FullName;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SHIPLEAN_BACKUP_TEMP"] = _folder })
            .Build();
        _files = new BackupTempFiles(new BackupsOptions("shiplean", "ShipLean", "SHIPLEAN_BACKUP_"), configuration, new FakeTimeProvider(Now));
    }

    [TearDown]
    public void RemoveFolder() => Directory.Delete(_folder, recursive: true);

    [Test]
    public async Task TempFiles_WhenClosed_ShouldBeDeleted()
    {
        var file = _files.Create();
        var path = file.Name;
        await file.WriteAsync(new byte[] { 1, 2, 3 });

        File.Exists(path).ShouldBeTrue();
        Path.GetDirectoryName(path).ShouldBe(_folder);
        Path.GetFileName(path).ShouldStartWith("shiplean-backup-");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).ShouldBe(OwnerOnly);
        }

        await file.DisposeAsync();

        File.Exists(path).ShouldBeFalse();
    }

    [Test]
    public async Task CreatePath_WhenAToolWritesToIt_ShouldReadItBackAndDeleteOnDispose()
    {
        var handle = _files.CreatePath();
        var path = handle.Name;
        new FileInfo(path).Length.ShouldBe(0);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).ShouldBe(OwnerOnly);
        }

        // As a tool would: opened again by its path while the handle is held.
        await using (var tool = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            await tool.WriteAsync(new byte[] { 1, 2, 3 });
        }

        using var read = new MemoryStream();
        await handle.CopyToAsync(read);
        read.ToArray().ShouldBe(new byte[] { 1, 2, 3 });
        await handle.DisposeAsync();
        File.Exists(path).ShouldBeFalse();
    }

    [Test]
    public async Task SweepOld_WhenFilesAreOldOrNewOrForeign_ShouldDeleteOnlyOwnOldOnes()
    {
        var old = $"shiplean-backup-{Guid.NewGuid():N}.tmp";
        var recent = $"shiplean-backup-{Guid.NewGuid():N}.tmp";
        var foreign = new[]
        {
            $"other-backup-{Guid.NewGuid():N}.tmp",
            $"x-shiplean-backup-{Guid.NewGuid():N}.tmp",
            "shiplean-backup-notes.tmp",
            $"shiplean-backup-{Guid.NewGuid():N}.dump",
            $"shiplean-backup-{Guid.NewGuid():N}.tmp-journal",
        };
        foreach (var name in new[] { old, old + "-journal", old + "-wal", old + "-shm", old + ".keep" }.Concat(foreign))
        {
            await WriteAsync(name, Now.AddHours(-25));
        }

        await WriteAsync(recent, Now.AddHours(-23));
        await WriteAsync(recent + "-wal", Now.AddHours(-25));

        _files.SweepOld();

        Directory.EnumerateFiles(_folder).Select(Path.GetFileName)
            .ShouldBe(foreign.Append(old + ".keep").Append(recent).Append(recent + "-wal"), ignoreOrder: true);
    }

    [Test]
    public async Task SweepOld_WhenAFileCannotBeDeleted_ShouldKeepItsDatabaseAndSweepTheRest()
    {
        var stuck = $"shiplean-backup-{Guid.NewGuid():N}.tmp";
        var old = $"shiplean-backup-{Guid.NewGuid():N}.tmp";
        await WriteAsync(stuck, Now.AddHours(-25));
        await WriteAsync(old, Now.AddHours(-25));
        // File.Delete refuses a folder, whoever runs the test.
        Directory.CreateDirectory(Path.Combine(_folder, stuck + "-wal"));

        _files.SweepOld();

        Directory.EnumerateFiles(_folder).Select(Path.GetFileName).ShouldBe([stuck]);
    }

    [Test]
    public void SweepOld_WhenTheFolderIsMissing_ShouldDoNothing()
    {
        Directory.Delete(_folder);

        Should.NotThrow(_files.SweepOld);

        Directory.Exists(_folder).ShouldBeFalse();
        Directory.CreateDirectory(_folder);
    }

    private async Task WriteAsync(string name, DateTimeOffset lastWrite)
    {
        var path = Path.Combine(_folder, name);
        await File.WriteAllTextAsync(path, "x");
        File.SetLastWriteTimeUtc(path, lastWrite.UtcDateTime);
    }
}
