namespace ShipLean.Backups;

// ---------- C9 Restore commands.
public interface IBackupFileTarget
{
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken);
    Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken);
}
