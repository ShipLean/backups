namespace ShipLean.Backups;

// Reads the Running ids, takes the lock, closes the abandoned rows, then adds the Running row (or moves Queued to Running). A refusal gives back the lock if this call took it.
public interface IBackupRunCoordinator
{
    Task<BackupBeginResult> BeginAsync(BackupBeginRequest request, BackupConfig snapshot, CancellationToken cancellationToken);
}
