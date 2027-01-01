namespace ShipLean.Backups;

// ---------- C8 Schedule, health and settings rules. All pure.
public sealed record BackupCronPreview(bool Valid, string? Error, string? Description, IReadOnlyList<DateTimeOffset> NextRuns);
