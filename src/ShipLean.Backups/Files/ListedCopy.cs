namespace ShipLean.Backups;

// One file copy as the bucket's listing showed it.
internal sealed record ListedCopy(string ObjectKey, int Generation, string Key, string? Version);
