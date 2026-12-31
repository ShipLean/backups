namespace ShipLean.Backups.Tests.Job;

internal sealed class JobDestinationFactory(JobDestination destination) : IBackupDestinationFactory
{
    public IBackupDestination Create(BackupDestinationConfig config) => destination;
}
