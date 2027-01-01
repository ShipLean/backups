namespace ShipLean.Backups;

// A small folder that goes into the run's archive, such as a key ring. Name is its folder name in the archive.
// A missing folder fails the run when Required; otherwise it is left out.
public sealed record BackupFolder(string Name, string Path, bool Required = true);
