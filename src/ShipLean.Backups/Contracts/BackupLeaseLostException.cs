namespace ShipLean.Backups;

public sealed class BackupLeaseLostException(string message, Exception? inner = null) : Exception(message, inner);
