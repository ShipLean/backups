namespace ShipLean.Backups;

// What an app's "Back up now" and the schedule call. It never waits for the run to finish and never throws for a refusal.
public interface IBackupTrigger
{
    Task<BackupTriggerResult> RequestAsync(BackupTriggerKind kind, string? requestedBy, DateTimeOffset? scheduledFor, CancellationToken cancellationToken);
}
