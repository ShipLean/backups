namespace ShipLean.Backups;

// Either Run and Lease are set, or Refusal is. The caller owns the lease.
public sealed record BackupBeginResult(BackupRun? Run, IBackupLease? Lease, BackupRefusal? Refusal);
