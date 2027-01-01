namespace ShipLean.Backups;

// Path is an absolute folder that already exists. The package never creates it: a missing mount must fail, not fill the local disk.
public sealed record FolderDestinationConfig(string Path);
