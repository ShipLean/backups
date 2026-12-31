namespace ShipLean.Backups;

public interface IBackupDestination : IAsyncDisposable
{
    Task PutAsync(string key, Stream content, CancellationToken cancellationToken);
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken);
    Task DeleteAsync(string key, CancellationToken cancellationToken);
    IAsyncEnumerable<BackupObject> ListAsync(string prefix, CancellationToken cancellationToken);
    Task<BackupProbeResult> ProbeAsync(CancellationToken cancellationToken);
}
