namespace ShipLean.Backups;

public sealed record BackupBeginRequest(BackupTriggerKind Trigger, string? RequestedBy, DateTimeOffset? ScheduledFor, BackupRun? Queued = null);
