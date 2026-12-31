using ShipLean.Backups.Destinations.S3;
using ShipLean.Backups.Testing.Copying;
using ShipLean.Backups.Tests.Support;

namespace ShipLean.Backups.Tests.Destinations.S3;

// BackupDestinationContract on the test S3 server: one bucket for the class, every test on its own keys.
[TestFixture]
public class S3BackupDestinationContractTests : BackupDestinationContract
{
    private static readonly BackupsOptions Options = new("my-app", "My App", "MYAPP_BACKUP_");

    private S3DestinationConfig _config = null!;
    private S3BackupDestination _destination = null!;
    private S3BackupDestination _unreachable = null!;

    [OneTimeSetUp]
    public async Task CreateDestinations()
    {
        _config = await TestServers.NewBucketAsync();
        _destination = new S3BackupDestination(_config, Options);
        _unreachable = new S3BackupDestination(_config with { SecretKey = "not-the-secret" }, Options);
    }

    [OneTimeTearDown]
    public async Task DisposeDestinations()
    {
        await _destination.DisposeAsync();
        await _unreachable.DisposeAsync();
    }

    protected override IBackupDestination Create() => _destination;

    protected override IBackupDestination CreateUnreachable() => _unreachable;

    protected override async Task<byte[]> ReadBackAsync(IBackupDestination destination, string key)
    {
        using var client = TestServers.CreateClient(_config);
        using var response = await client.GetObjectAsync(_config.Bucket, key);
        using var read = new MemoryStream();
        await response.ResponseStream.CopyToAsync(read);
        return read.ToArray();
    }
}
