namespace ShipLean.Backups;

// One per provider, all registered; the factory picks by Provider and throws BackupDestinationException for an unknown one.
public interface IBackupDestinationProvider
{
    string Provider { get; }
    IBackupDestination Create(BackupDestinationConfig config);
}
