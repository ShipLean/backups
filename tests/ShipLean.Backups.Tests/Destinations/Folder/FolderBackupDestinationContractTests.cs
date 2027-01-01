using ShipLean.Backups.Destinations.Folder;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Destinations.Folder;

// BackupDestinationContract on a real folder.
[TestFixture]
public class FolderBackupDestinationContractTests : BackupDestinationContract
{
    private static readonly BackupsOptions Options = new("my-app", "My App", "MYAPP_BACKUP_");

    private string _folder = null!;
    private FolderBackupDestination _destination = null!;
    private FolderBackupDestination _unreachable = null!;

    [OneTimeSetUp]
    public void CreateDestinations()
    {
        _folder = Directory.CreateTempSubdirectory("backups-folder-").FullName;
        _destination = new FolderBackupDestination(new FolderDestinationConfig(_folder), Options, TimeProvider.System);
        _unreachable = new FolderBackupDestination(new FolderDestinationConfig(Path.Join(_folder, "not-mounted")), Options, TimeProvider.System);
    }

    [OneTimeTearDown]
    public async Task DisposeDestinations()
    {
        await _destination.DisposeAsync();
        await _unreachable.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    protected override IBackupDestination Create() => _destination;

    protected override IBackupDestination CreateUnreachable() => _unreachable;

    protected override Task<byte[]> ReadBackAsync(IBackupDestination destination, string key) =>
        File.ReadAllBytesAsync(Path.Join(_folder, key));
}
