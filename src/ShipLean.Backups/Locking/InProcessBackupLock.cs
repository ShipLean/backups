namespace ShipLean.Backups.Locking;

// For an app that runs as one process, as an app on SQLite does. Register it once: each instance is a lock of its own.
// Its lease is never lost.
public sealed class InProcessBackupLock : IBackupLock
{
    private Lease? _holder;

    public Task<IBackupLease?> TryTakeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lease = new Lease(this);
        return Task.FromResult<IBackupLease?>(Interlocked.CompareExchange(ref _holder, lease, null) is null ? lease : null);
    }

    public Task<bool> IsHeldAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Volatile.Read(ref _holder) is not null);
    }

    private sealed class Lease(InProcessBackupLock owner) : IBackupLease
    {
        private bool _disposed;

        public CancellationToken Lost => CancellationToken.None;

        public Task EnsureHeldAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Task.CompletedTask;
        }

        // Frees the lock only while this lease holds it, so that disposing twice leaves the next holder alone.
        public ValueTask DisposeAsync()
        {
            _disposed = true;
            Interlocked.CompareExchange(ref owner._holder, null, this);
            return ValueTask.CompletedTask;
        }
    }
}
