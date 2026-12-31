namespace ShipLean.Backups.Testing.Runs;

// For a lock that can be taken from its holder, such as one that lives with a database connection.
public abstract class LosableBackupLockContract : BackupLockContract
{
    // Takes the lock from the holder of the lease, such as by ending its database session. The lock is free on return.
    protected abstract Task LoseAsync(IBackupLock backupLock, IBackupLease lease);

    [Test]
    public async Task EnsureHeld_WhenTheLeaseIsLost_ShouldThrowAndSignalLost()
    {
        var backupLock = await CreateAsync();
        await using var lease = (await backupLock.TryTakeAsync(default)).ShouldNotBeNull();

        await LoseAsync(backupLock, lease);

        await Should.ThrowAsync<BackupLeaseLostException>(() => lease.EnsureHeldAsync(default));
        lease.Lost.IsCancellationRequested.ShouldBeTrue();
        await Should.ThrowAsync<BackupLeaseLostException>(() => lease.EnsureHeldAsync(default));
    }

    [Test]
    public async Task Dispose_WhenALostLeaseIsReleased_ShouldLeaveTheNewHolderAlone()
    {
        var backupLock = await CreateAsync();
        var other = await OpenAnotherAsync(backupLock);
        var lost = (await backupLock.TryTakeAsync(default)).ShouldNotBeNull();
        await LoseAsync(backupLock, lost);
        (await other.IsHeldAsync(default)).ShouldBeFalse();
        await using var next = (await other.TryTakeAsync(default)).ShouldNotBeNull();

        await lost.DisposeAsync();

        (await other.IsHeldAsync(default)).ShouldBeTrue();
        await next.EnsureHeldAsync(default);
    }
}
