namespace ShipLean.Backups;

public sealed class BackupDestinationException(string message, Exception? inner = null) : Exception(message, inner);
