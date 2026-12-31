namespace ShipLean.Backups;

public interface IBackupCron
{
    BackupCronPreview Preview(string cron, DateTimeOffset from, int count = 5);
    DateTimeOffset? Next(string cron, DateTimeOffset after);
    string? Validate(string cron);
}
