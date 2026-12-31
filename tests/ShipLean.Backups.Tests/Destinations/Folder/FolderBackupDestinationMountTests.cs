using System.Runtime.CompilerServices;
using ShipLean.Backups.Destinations.Folder;

namespace ShipLean.Backups.Tests.Destinations.Folder;

// A share that goes away, or comes back, between two reads of the disk. Each test moves files at exactly that moment by
// wrapping one of the destination's two reads.
[TestFixture]
public class FolderBackupDestinationMountTests
{
    private static readonly BackupsOptions Options = new("my-app", "My App", "MYAPP_BACKUP_");

    private string _base = null!;
    private string _root = null!;
    private string _away = null!;
    private FolderBackupDestination _destination = null!;

    [SetUp]
    public async Task CreateFolders()
    {
        _base = Directory.CreateTempSubdirectory("backups-mount-").FullName;
        _root = Directory.CreateDirectory(Path.Join(_base, "root")).FullName;
        _away = Path.Join(_base, "away");
        _destination = new FolderBackupDestination(new FolderDestinationConfig(_root), Options, TimeProvider.System);
        foreach (var i in Enumerable.Range(1, 5))
        {
            await _destination.PutAsync($"attachments/g1/f{i}", new MemoryStream([1]), CancellationToken.None);
        }
    }

    [TearDown]
    public async Task DeleteFolders()
    {
        await _destination.DisposeAsync();
        Directory.Delete(_base, recursive: true);
    }

    [TestCase("list")]
    [TestCase("exists")]
    [TestCase("delete")]
    [TestCase("put")]
    public async Task Every_WhenTheShareGoesBetweenTwoPartsOfAKey_ShouldFail(string call)
    {
        OnLook(Full("attachments/g1"), () => Directory.Move(Full("attachments"), _away));

        var error = await Should.ThrowAsync<BackupDestinationException>(() => CallAsync(call));

        error.Message.ShouldContain("may not be mounted");
        Directory.Exists(Full("attachments")).ShouldBeFalse();
    }

    [Test]
    public async Task Exists_WhenTheShareGoesAndComesBackBetweenTwoLooks_ShouldBeTrue()
    {
        var file = Full("attachments/g1/f1");
        OnLook(file, () => File.Move(file, _away));
        OnLookAfter(file, Full("attachments/g1"), () => File.Move(_away, file));

        (await _destination.ExistsAsync("attachments/g1/f1", CancellationToken.None)).ShouldBeTrue();
    }

    [Test]
    public async Task List_WhenTheShareGoesAndComesBackWhileAFolderIsRead_ShouldListEveryFile()
    {
        var folder = Full("attachments/g1");
        OnRead(folder, entries =>
        {
            Directory.Move(folder, _away);
            foreach (var entry in entries)
            {
                entry.Refresh();
            }

            Directory.Move(_away, folder);
        });

        (await ListAsync()).Count.ShouldBe(5);
    }

    [Test]
    public async Task List_WhenTheShareComesBackBetweenTheLookAtAFileAndAtItsFolder_ShouldListEveryFile()
    {
        var file = Full("attachments/g1/f1");
        OnLook(file, () => File.Move(file, _away));
        OnLookAfter(file, Full("attachments/g1"), () => File.Move(_away, file));

        (await ListAsync()).Count.ShouldBe(5);
    }

    [Test]
    public async Task List_WhenTheShareComesBackBetweenTheSizeOfAFileAndTheLookAtItsFolder_ShouldListEveryFile()
    {
        var file = Full("attachments/g1/f1");
        var look = Look(_destination);
        var gone = false;
        Look(_destination) = asked =>
        {
            var answer = look(asked);
            if (asked == file && !gone)
            {
                gone = true;
                File.Move(file, _away);
            }

            return answer;
        };
        OnLookAfter(file, Full("attachments/g1"), () => File.Move(_away, file));

        (await ListAsync()).Count.ShouldBe(5);
    }

    [Test]
    public async Task List_WhenAFolderBecomesAFileWhileItIsListed_ShouldFail()
    {
        var folder = Full("attachments/g1");
        OnRead(Full("attachments"), _ =>
        {
            Directory.Move(folder, _away);
            File.WriteAllText(folder, "a file now");
        });

        await Should.ThrowAsync<BackupDestinationException>(ListAsync);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_attributesOf")]
    private static extern ref Func<string, FileAttributes> Look(FolderBackupDestination destination);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_entriesOf")]
    private static extern ref Func<DirectoryInfo, FileSystemInfo[]> Read(FolderBackupDestination destination);

    // Runs action once, just before the first look at path.
    private void OnLook(string path, Action action)
    {
        var look = Look(_destination);
        Action? pending = action;
        Look(_destination) = asked =>
        {
            if (asked == path)
            {
                Interlocked.Exchange(ref pending, null)?.Invoke();
            }

            return look(asked);
        };
    }

    // Runs action once, just before the first look at path that follows a look at first.
    private void OnLookAfter(string first, string path, Action action)
    {
        var look = Look(_destination);
        var seen = false;
        Action? pending = action;
        Look(_destination) = asked =>
        {
            if (seen && asked == path)
            {
                Interlocked.Exchange(ref pending, null)?.Invoke();
            }

            seen |= asked == first;
            return look(asked);
        };
    }

    // Runs action once, just after folder was read.
    private void OnRead(string folder, Action<FileSystemInfo[]> action)
    {
        var read = Read(_destination);
        Action<FileSystemInfo[]>? pending = action;
        Read(_destination) = asked =>
        {
            var entries = read(asked);
            if (asked.FullName == folder)
            {
                Interlocked.Exchange(ref pending, null)?.Invoke(entries);
            }

            return entries;
        };
    }

    private string Full(string key) => Path.Join(_root, key);

    private Task CallAsync(string call) => call switch
    {
        "list" => ListAsync("attachments/g1/"),
        "exists" => _destination.ExistsAsync("attachments/g1/f1", CancellationToken.None),
        "delete" => _destination.DeleteAsync("attachments/g1/f1", CancellationToken.None),
        "put" => _destination.PutAsync("attachments/g1/f1", new MemoryStream([2]), CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, "Unknown call."),
    };

    private Task<IReadOnlyList<BackupObject>> ListAsync() => ListAsync("attachments/");

    private async Task<IReadOnlyList<BackupObject>> ListAsync(string prefix) =>
        await _destination.ListAsync(prefix, CancellationToken.None).ToListAsync();
}
