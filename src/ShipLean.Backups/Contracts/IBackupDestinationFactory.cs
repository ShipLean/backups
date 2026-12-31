namespace ShipLean.Backups;

public interface IBackupDestinationFactory
{
    IBackupDestination Create(BackupDestinationConfig config);
}
