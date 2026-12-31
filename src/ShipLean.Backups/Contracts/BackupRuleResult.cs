namespace ShipLean.Backups;

// Exactly one of the two is set.
public sealed record BackupRuleResult<T>(T? Value, BackupSettingsError? Error);
