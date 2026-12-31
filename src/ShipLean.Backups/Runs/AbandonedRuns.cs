namespace ShipLean.Backups.Runs;

// Closes the Running rows of runs whose process is gone, for when nothing starts another run: a start closes them itself,
// but with the schedule off and a separate worker none happens, and Back up now stays busy. A live run holds the lock,
// so a row is closed only after two looks in a row saw it Running with the lock free. One caller at a time.
public sealed class AbandonedRuns(IBackupRunStore store, IBackupLock backupLock, TimeProvider clock)
{
    // The coordinator closes such rows with it too.
    public const string Error = "Abandoned: the instance running it stopped.";

    private HashSet<Guid> _suspects = [];

    public async Task LookAsync(CancellationToken cancellationToken)
    {
        // Forgotten first, so a look that fails or finds the lock held starts the count again.
        var before = _suspects;
        _suspects = [];
        // Read before the lock is looked at: a run that starts after this read is not among them.
        var running = await store.RunningAsync(cancellationToken);
        if (running.Count == 0 || await backupLock.IsHeldAsync(cancellationToken))
        {
            return;
        }
        _suspects = [.. running];
        var abandoned = running.Where(before.Contains).ToList();
        if (abandoned.Count == 0)
        {
            return;
        }
        await using var lease = await backupLock.TryTakeAsync(cancellationToken);
        if (lease is null)
        {
            _suspects = [];
            return;
        }
        await store.CloseAbandonedAsync(abandoned, Error, clock.GetUtcNow(), cancellationToken);
    }
}
