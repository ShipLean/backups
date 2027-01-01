namespace ShipLean.Backups;

// ---------- C3 Destinations. Every failure is a BackupDestinationException whose message holds no secret, except cancellation,
// which stays an OperationCanceledException, and ProbeAsync, which returns a failure as its result. Whoever creates a
// destination disposes it.
public sealed record BackupObject(string Key, long Size);
