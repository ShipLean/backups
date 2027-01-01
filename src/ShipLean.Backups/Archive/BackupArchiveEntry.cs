namespace ShipLean.Backups;

// One file of a run's archive. Name is "database.<extension>" for the database, "<folder>/<relative path>" for a folder
// file and the key for a copied file, which alone has a content type. Content is valid until the next entry is read.
public sealed record BackupArchiveEntry(BackupArchiveEntryKind Kind, string Name, string? ContentType, Stream Content);
