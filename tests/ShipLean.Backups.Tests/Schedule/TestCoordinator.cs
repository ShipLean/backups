using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Schedule;

// IBackupRunCoordinator over the in-memory lock and store, doing what its contract says in the order it says.
public sealed class TestCoordinator(InMemoryBackupLock gate, InMemoryBackupRunStore store, TimeProvider clock) : IBackupRunCoordinator
{
    private int _calls;

    // Awaited before anything else, so a test can hold callers back.
    public Func<Task>? BeforeBegin { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    public async Task<BackupBeginResult> BeginAsync(BackupBeginRequest request, BackupConfig snapshot, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        if (BeforeBegin is { } before)
        {
            await before();
        }
        var running = await store.RunningAsync(cancellationToken);
        if (await gate.TryTakeAsync(cancellationToken) is not { } lease)
        {
            return new BackupBeginResult(null, null, BackupRefusal.Busy);
        }
        var now = clock.GetUtcNow();
        await store.CloseAbandonedAsync(running, "abandoned", now, cancellationToken);
        var run = (request.Queued ?? BackupRuns.Running(now, request.RequestedBy)) with
        {
            Trigger = request.Trigger, State = BackupRunState.Running, ScheduledFor = request.ScheduledFor, StartedAt = now,
            PassphraseGeneration = snapshot.PassphraseGeneration, DestinationId = BackupDestinationId.Of(snapshot.Destination),
        };
        BackupRefusal? refusal;
        if (request.Queued is null)
        {
            refusal = await store.TryAddRunningAsync(run, cancellationToken);
        }
        else
        {
            refusal = await store.TryStartQueuedAsync(run, cancellationToken) ? null : BackupRefusal.Busy;
        }
        if (refusal is null)
        {
            return new BackupBeginResult(run, lease, null);
        }
        await lease.DisposeAsync();
        return new BackupBeginResult(null, null, refusal);
    }
}
