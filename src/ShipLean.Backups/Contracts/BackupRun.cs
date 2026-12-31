namespace ShipLean.Backups;

public sealed record BackupRun(
    Guid Id, BackupTriggerKind Trigger, BackupRunState State, DateTimeOffset? ScheduledFor, DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt, string? RequestedBy, int PassphraseGeneration, string? DatabaseObjectKey, long? DatabaseBytes,
    int? FilesCopied, long? FilesBytes, int? FilesMissing, string? Error, DateTimeOffset? PrunedAt, string Host, string? DestinationId);
