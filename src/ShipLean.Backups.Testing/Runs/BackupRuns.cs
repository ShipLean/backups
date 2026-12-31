namespace ShipLean.Backups.Testing.Runs;

// Valid rows for tests. Each row has a new id; change anything else with "with".
public static class BackupRuns
{
    public const string Host = "test-host";

    public static readonly string DestinationId = new('a', 64);

    public static BackupRun Running(DateTimeOffset startedAt, string? requestedBy = null) => new(
        Guid.CreateVersion7(startedAt), BackupTriggerKind.Manual, BackupRunState.Running, null, startedAt, null, requestedBy,
        1, null, null, null, null, null, null, null, Host, DestinationId);

    public static BackupRun Scheduled(DateTimeOffset occurrence, DateTimeOffset startedAt) =>
        Running(startedAt) with { Trigger = BackupTriggerKind.Scheduled, ScheduledFor = occurrence };

    // A manual request that no worker has started yet.
    public static BackupRun Queued(DateTimeOffset requestedAt, string? requestedBy = null) =>
        Running(requestedAt, requestedBy) with { State = BackupRunState.Queued };

    public static BackupRun Skipped(DateTimeOffset occurrence, DateTimeOffset now) => Scheduled(occurrence, now) with
    {
        State = BackupRunState.Skipped, FinishedAt = now, PassphraseGeneration = 0, DestinationId = null,
    };
}
