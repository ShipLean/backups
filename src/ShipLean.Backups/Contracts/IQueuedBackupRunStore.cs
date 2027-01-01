namespace ShipLean.Backups;

// Only for an app whose web process can't run the backup itself (UseQueuedRuns).
public interface IQueuedBackupRunStore : IBackupRunStore
{
    // A Manual run, with StartedAt set to the time of the request. False when a row is already Queued or Running.
    Task<bool> TryAddQueuedAsync(BackupRun run, CancellationToken cancellationToken);
    Task<BackupRun?> NextQueuedAsync(CancellationToken cancellationToken);

    // Queued to Failed, for a request that can't be started. False when the row is no longer Queued.
    Task<bool> FailQueuedAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken);

    // Queued to Running with the worker's values, StartedAt included. False when the row is no longer Queued or another is Running.
    Task<bool> TryStartQueuedAsync(BackupRun running, CancellationToken cancellationToken);
}
