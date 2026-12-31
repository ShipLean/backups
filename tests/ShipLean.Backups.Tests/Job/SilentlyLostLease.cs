namespace ShipLean.Backups.Tests.Job;

// A lock that is gone before its loss check has run: Lost is not cancelled yet, and only asking shows it.
internal sealed class SilentlyLostLease(IBackupLease inner) : IBackupLease
{
    private int _asked;

    public bool Gone { get; set; }

    // Gone from this time of asking on.
    public int GoneFrom { get; init; } = int.MaxValue;

    public Exception Error { get; init; } = new BackupLeaseLostException("The backup lock was lost.");

    public CancellationToken Lost => inner.Lost;

    public Task EnsureHeldAsync(CancellationToken cancellationToken) =>
        Gone || ++_asked >= GoneFrom ? Task.FromException(Error) : inner.EnsureHeldAsync(cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
