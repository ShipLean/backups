namespace ShipLean.Backups.Testing.Runs;

// The backup lock in memory. Lose() takes it from whoever holds it, as a dropped database connection would.
public sealed class InMemoryBackupLock : IBackupLock
{
    private readonly Lock _gate = new();
    private Lease? _holder;

    public Task<IBackupLease?> TryTakeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_holder is not null)
            {
                return Task.FromResult<IBackupLease?>(null);
            }

            _holder = new Lease(this);
            return Task.FromResult<IBackupLease?>(_holder);
        }
    }

    public Task<bool> IsHeldAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_holder is not null);
        }
    }

    public void Lose()
    {
        // Cancelled inside the gate, so the holder can't dispose its lease in between.
        lock (_gate)
        {
            _holder?.Lose();
            _holder = null;
        }
    }

    private void Release(Lease lease)
    {
        lock (_gate)
        {
            if (_holder == lease)
            {
                _holder = null;
            }
        }
    }

    private sealed class Lease : IBackupLease
    {
        private readonly InMemoryBackupLock _owner;
        private readonly CancellationTokenSource _lost = new();

        private bool _disposed;

        public Lease(InMemoryBackupLock owner)
        {
            _owner = owner;
            Lost = _lost.Token;
        }

        // Kept, so that it can still be read after the lease is disposed.
        public CancellationToken Lost { get; }

        public Task EnsureHeldAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _lost.IsCancellationRequested
                ? Task.FromException(new BackupLeaseLostException("The backup lock was lost."))
                : Task.CompletedTask;
        }

        public void Lose() => _lost.Cancel();

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            _owner.Release(this);
            _lost.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
