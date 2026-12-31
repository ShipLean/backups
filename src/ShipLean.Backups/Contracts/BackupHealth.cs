namespace ShipLean.Backups;

public enum BackupHealth { NotConfigured, WaitingForWorker, Running, Failing, Overdue, NeverRun, Ok }
