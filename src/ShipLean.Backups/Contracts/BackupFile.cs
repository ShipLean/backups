namespace ShipLean.Backups;

// Version is null unless the source is Versioned; then it is 1 to 32 characters of [0-9A-Za-z] that sort oldest first.
// A key never gets a version it had before, not even when it was deleted in between or an older database was restored:
// the copy that is already there would be taken for the new one. So take it from the time of the save, not from a counter
// in the database.
public sealed record BackupFile(string Key, string? Version = null);
