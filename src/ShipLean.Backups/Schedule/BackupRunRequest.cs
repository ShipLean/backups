namespace ShipLean.Backups.Schedule;

// A run that has begun and the worker runs: its row, its lease (owned by the worker from here on) and the config snapshot
// it was begun with.
public sealed record BackupRunRequest(BackupRun Run, IBackupLease Lease, BackupConfig Snapshot);
