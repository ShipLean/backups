namespace ShipLean.Backups;

// Exactly one of the two is set.
public sealed record BackupTriggerResult(BackupRun? Run, BackupRefusal? Refusal);
