namespace ShipLean.Backups;

// Version is that of the bytes in Content, which may be newer than the one listed. Null unless the source is Versioned.
public sealed record BackupFileContent(Stream Content, string ContentType, string? Version = null);
