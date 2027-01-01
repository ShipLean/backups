namespace ShipLean.Backups;

public interface IBackupFileCopier
{
    Task<FileCopyResult> CopyAsync(IBackupDestination destination, string prefix, int generation, string passphrase, CancellationToken cancellationToken);

    // Deletes file copies of generations older than current that are not in kept. Returns how many objects went.
    Task<int> RemoveUnusedGenerationsAsync(IBackupDestination destination, string prefix, int current, IReadOnlySet<int> kept, CancellationToken cancellationToken);
}
