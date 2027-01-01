namespace ShipLean.Backups;

// Rows are never deleted. Every method is one atomic statement or transaction. The package holds the lock when it calls
// CloseAbandonedAsync, TryAddRunningAsync, TryStartQueuedAsync and ClaimPruneAsync. A process can lose the lock just after
// checking it, so each write must also be safe when it comes late: a run's writes do nothing once its row is closed, and
// a late prune claims only rows that newer rows have pushed out already.
public interface IBackupRunStore
{
    // The ids of every Running row. The coordinator reads them before it tries the lock, and closes only those once it
    // has it: a run that another process started later is never among them, even when this process has lost the lock.
    Task<IReadOnlyList<Guid>> RunningAsync(CancellationToken cancellationToken);

    // Marks those of ids that are still Running as Failed with error. Returns how many.
    Task<int> CloseAbandonedAsync(IReadOnlyList<Guid> ids, string error, DateTimeOffset now, CancellationToken cancellationToken);

    // Null when the row was added. OccurrenceTaken when a Scheduled run's ScheduledFor already has a row, Busy when another
    // row is Running; OccurrenceTaken when both apply. One statement checks and adds.
    Task<BackupRefusal?> TryAddRunningAsync(BackupRun run, CancellationToken cancellationToken);

    // Called once the database object is uploaded and before files are copied. False when the row is no longer Running.
    Task<bool> RecordDatabaseAsync(Guid id, string objectKey, long bytes, CancellationToken cancellationToken);

    // False when the row is no longer Running.
    Task<bool> SucceedAsync(Guid id, BackupOutcome outcome, DateTimeOffset now, CancellationToken cancellationToken);

    // False when the row is no longer Running.
    Task<bool> FailAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken);

    // Among this destination's Succeeded and Failed rows that have a DatabaseObjectKey and no PrunedAt, sets PrunedAt on
    // all but the newest keepCount (by StartedAt, then Id) and returns those it set. The newest Succeeded row is never
    // claimed, even when it is not among them: it is the last backup known to be complete. The package never passes a keepCount below 1.
    Task<IReadOnlyList<BackupRun>> ClaimPruneAsync(string destinationId, int keepCount, DateTimeOffset now, CancellationToken cancellationToken);

    // Newest first, without Skipped rows. Newest is by StartedAt, then Id, here and in LastSuccessAsync.
    Task<IReadOnlyList<BackupRun>> RecentAsync(int count, CancellationToken cancellationToken);
    Task<BackupRun?> LastSuccessAsync(CancellationToken cancellationToken);
    Task<DateTimeOffset?> LatestOccurrenceAsync(CancellationToken cancellationToken);

    // Adds the Skipped row. Does nothing when the occurrence already has a row.
    Task RecordSkippedAsync(BackupRun skipped, CancellationToken cancellationToken);
}
