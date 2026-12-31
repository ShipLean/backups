using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Doubles.Copying;

public class InMemoryBackupDestinationContractTests : BackupDestinationContract
{
    protected override IBackupDestination Create() => new InMemoryBackupDestination();

    protected override bool CanReadBack => true;

    protected override Task<byte[]> ReadBackAsync(IBackupDestination destination, string key) =>
        Task.FromResult(((InMemoryBackupDestination)destination).Read(key));

    protected override IBackupDestination CreateUnreachable()
    {
        var destination = new InMemoryBackupDestination();
        destination.Fail(BackupProbeResult.WriteStep);
        destination.Fail(BackupProbeResult.ReadStep);
        destination.Fail(BackupProbeResult.DeleteStep);
        return destination;
    }
}
