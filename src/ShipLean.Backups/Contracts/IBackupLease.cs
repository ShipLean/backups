namespace ShipLean.Backups;

public interface IBackupLease : IAsyncDisposable
{
    CancellationToken Lost { get; }
    Task EnsureHeldAsync(CancellationToken cancellationToken);
}
