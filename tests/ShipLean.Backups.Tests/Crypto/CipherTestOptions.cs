namespace ShipLean.Backups.Tests.Crypto;

// ShipLean's own names, which its recorded files and messages were made with.
internal static class CipherTestOptions
{
    public static BackupsOptions ShipLean { get; } = new("shiplean", "ShipLean", "SHIPLEAN_BACKUP_") { FilesName = "attachments" };
}
