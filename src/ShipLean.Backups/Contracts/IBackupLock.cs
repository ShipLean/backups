namespace ShipLean.Backups;

public interface IBackupLock
{
    // Null when someone else holds it. Never waits.
    Task<IBackupLease?> TryTakeAsync(CancellationToken cancellationToken);
    Task<bool> IsHeldAsync(CancellationToken cancellationToken);
}
