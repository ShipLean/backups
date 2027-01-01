namespace ShipLean.Backups;

// Field is one of the BackupSettingsRules.*Field constants. Message never repeats the value.
public sealed record BackupSettingsError(string Field, string Message);
