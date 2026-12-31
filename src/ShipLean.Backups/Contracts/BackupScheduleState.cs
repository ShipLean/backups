namespace ShipLean.Backups;

public sealed record BackupScheduleState(bool Enabled, string Cron, DateTimeOffset UpdatedAt);
