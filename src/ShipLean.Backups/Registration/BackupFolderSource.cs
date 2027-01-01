namespace ShipLean.Backups.Registration;

// What AddFolder registers, one for each call. A null Folder means the app has no such folder here: leave it out.
internal sealed record BackupFolderSource(BackupFolder? Folder);
