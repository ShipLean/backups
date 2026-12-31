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

    // Taking never waits. The limit leaves a busy machine room, and also ends a wait that ignores cancellation.
    [Test]
    public async Task TryTake_WhenHeld_ShouldReturnNullAtOnce()
    {
        var backupLock = await CreateAsync();
        var other = await OpenAnotherAsync(backupLock);
        await using var lease = await backupLock.TryTakeAsync(default);

        var second = await TakeAtOnceAsync(other);
        var third = await TakeAtOnceAsync(backupLock);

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
        for (var round = 0; round < 5; round++)
        {
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = new List<Task>();
            var takes = new List<Task<IBackupLease?>>();
            for (var i = 0; i < 8; i++)
            {
                var other = await OpenAnotherAsync(backupLock);
                var warm = new TaskCompletionSource();
                ready.Add(warm.Task);
                takes.Add(Task.Run(async () =>
                {
                    await other.IsHeldAsync(default);
                    warm.SetResult();
                    await go.Task;
                    return await other.TryTakeAsync(default);
                }));
            }

            await Task.WhenAny(Task.WhenAll(ready), Task.WhenAny(takes));
            go.SetResult();
            var leases = (await Task.WhenAll(takes)).OfType<IBackupLease>().ToList();

            leases.Count.ShouldBe(1);
            await leases[0].DisposeAsync();
        }
    }

    // Takes on another thread, so that a lock that blocks its caller is caught too.
    private static async Task<IBackupLease?> TakeAtOnceAsync(IBackupLock backupLock)
    {
        using var done = new CancellationTokenSource();
        var take = Task.Run(() => backupLock.TryTakeAsync(default));

        var first = await Task.WhenAny(take, Task.Delay(TimeSpan.FromSeconds(3), done.Token));

        first.ShouldBe(take, "TryTakeAsync waited for a lock that is held.");
        await done.CancelAsync();
        return await take;
    }
}
