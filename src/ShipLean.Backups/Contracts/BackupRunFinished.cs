namespace ShipLean.Backups;

public sealed record BackupRunFinished(Guid RunId, BackupTriggerKind Trigger, string Provider, bool Succeeded, DateTimeOffset StartedAt, DateTimeOffset FinishedAt);
