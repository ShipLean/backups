namespace ShipLean.Backups;

// ---------- C6 Runs, the store the app implements over its own tables, and the lock.
public enum BackupRunState { Queued, Running, Succeeded, Failed, Skipped }
