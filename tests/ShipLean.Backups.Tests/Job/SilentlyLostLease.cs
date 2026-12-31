namespace ShipLean.Backups.Tests.Job;

// A lock that is gone before its loss check has run: Lost is not cancelled yet, and only asking shows it.
internal sealed class SilentlyLostLease(IBackupLease inner) : IBackupLease
{
    public bool Gone { get; set; }

    public CancellationToken Lost => inner.Lost;

    public Task EnsureHeldAsync(CancellationToken cancellationToken) =>
        Gone ? Task.FromException(new BackupLeaseLostException("The backup lock was lost.")) : inner.EnsureHeldAsync(cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
