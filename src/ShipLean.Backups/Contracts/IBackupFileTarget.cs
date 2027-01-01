namespace ShipLean.Backups;

// ---------- C9 Restore commands.
// A key comes from a backup and is only known to be a relative path with "/". A target that writes files checks what its
// own system adds to that, such as "C:" on Windows.
public interface IBackupFileTarget
{
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken);
    Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken);
}
