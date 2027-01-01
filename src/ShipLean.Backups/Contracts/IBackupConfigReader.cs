namespace ShipLean.Backups;

public interface IBackupConfigReader
{
    Task<BackupConfig?> ReadAsync(CancellationToken cancellationToken);
}
