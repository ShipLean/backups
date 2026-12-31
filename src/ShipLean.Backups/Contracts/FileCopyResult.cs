namespace ShipLean.Backups;

public sealed record FileCopyResult(int Copied, long Bytes, int Missing, int Removed);
