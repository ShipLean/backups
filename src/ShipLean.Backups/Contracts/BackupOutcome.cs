namespace ShipLean.Backups;

// A store whose app only has FailRun sources may drop FilesMissing and read it back as 0.
public sealed record BackupOutcome(int FilesCopied, long FilesBytes, int FilesMissing);
