namespace ShipLean.Backups;

// Version is null unless the source is Versioned; then it is 1 to 32 characters of [0-9A-Za-z] that sort oldest first.
public sealed record BackupFile(string Key, string? Version = null);
