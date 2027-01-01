namespace ShipLean.Backups;

public sealed class BackupDecryptException(string message, Exception? inner = null) : Exception(message, inner);
