namespace ShipLean.Backups.Testing.Runs;

// What IBackupLock promises. Derive from this in your test project and give it your lock.
public abstract class BackupLockContract
{
    // A lock nobody holds.
    protected abstract Task<IBackupLock> CreateAsync();

    // The same lock as another process sees it. Override it when that is another instance.
    protected virtual Task<IBackupLock> OpenAnotherAsync(IBackupLock backupLock) => Task.FromResult(backupLock);

    [Test]
    public async Task TryTake_WhenFree_ShouldHoldTheLock()
    {
        var backupLock = await CreateAsync();
        var other = await OpenAnotherAsync(backupLock);
        (await other.IsHeldAsync(default)).ShouldBeFalse();

        await using var lease = await backupLock.TryTakeAsync(default);

        lease.ShouldNotBeNull();
        (await backupLock.IsHeldAsync(default)).ShouldBeTrue();
        (await other.IsHeldAsync(default)).ShouldBeTrue();
        await lease.EnsureHeldAsync(default);
        lease.Lost.IsCancellationRequested.ShouldBeFalse();
    }

    // A lock that waits is cancelled by the timeout, which fails the test.
    [Test]
    public async Task TryTake_WhenHeld_ShouldReturnNullAtOnce()
    {
        var backupLock = await CreateAsync();
        var other = await OpenAnotherAsync(backupLock);
        await using var lease = await backupLock.TryTakeAsync(default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var second = await other.TryTakeAsync(timeout.Token);
        var third = await backupLock.TryTakeAsync(timeout.Token);

        second.ShouldBeNull();
        third.ShouldBeNull();
        (await other.IsHeldAsync(default)).ShouldBeTrue();
    }

    [Test]
    public async Task Dispose_WhenLeaseIsReleased_ShouldFreeTheLock()
    {
        var backupLock = await CreateAsync();
        var other = await OpenAnotherAsync(backupLock);
        var first = (await backupLock.TryTakeAsync(default)).ShouldNotBeNull();

        await first.DisposeAsync();

        (await other.IsHeldAsync(default)).ShouldBeFalse();
        await using var second = await other.TryTakeAsync(default);
        second.ShouldNotBeNull();
        await first.DisposeAsync();
        (await backupLock.IsHeldAsync(default)).ShouldBeTrue();
    }

    [Test]
    public async Task TryTake_WhenCalledAtOnce_ShouldGiveOneLease()
    {
        var backupLock = await CreateAsync();
        var go = new TaskCompletionSource();
        var takes = new List<Task<IBackupLease?>>();
        for (var i = 0; i < 8; i++)
        {
            var other = await OpenAnotherAsync(backupLock);
            takes.Add(Task.Run(async () =>
            {
                await go.Task;
                return await other.TryTakeAsync(default);
            }));
        }

        go.SetResult();
        var leases = (await Task.WhenAll(takes)).OfType<IBackupLease>().ToList();

        leases.Count.ShouldBe(1);
        await leases[0].DisposeAsync();
    }
}
