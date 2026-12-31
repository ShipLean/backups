namespace ShipLean.Backups;

// For an app's own usage events. Any number may be registered; one that throws is logged and changes nothing.
public interface IBackupObserver
{
    void RunFinished(BackupRunFinished finished);
}
