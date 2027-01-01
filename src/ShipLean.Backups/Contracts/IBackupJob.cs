namespace ShipLean.Backups;

// One run under a lease the caller owns. Records its own outcome and never throws for a failed backup.
public interface IBackupJob
{
    Task RunAsync(BackupRun run, IBackupLease lease, BackupConfig snapshot, CancellationToken cancellationToken);
}
