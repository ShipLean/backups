namespace ShipLean.Backups;

public sealed class DatabaseCopyException(string message, Exception? inner = null) : Exception(message, inner);
