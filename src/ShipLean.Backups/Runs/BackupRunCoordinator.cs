using System.Net;

namespace ShipLean.Backups.Runs;

public sealed class BackupRunCoordinator(IBackupRunStore store, IBackupLock backupLock, TimeProvider clock) : IBackupRunCoordinator
{
    private const string AbandonedError = "Abandoned: the instance running it stopped.";

    private static readonly string Host = Dns.GetHostName();

    public async Task<BackupBeginResult> BeginAsync(BackupBeginRequest request, BackupConfig snapshot, CancellationToken cancellationToken)
    {
        // Read before the lock is tried. Once it is taken, whoever ran these is gone. A run that starts after this read
        // is not among them, so it is left alone even when this process has already lost the lock again.
        var running = await store.RunningAsync(cancellationToken);
        var lease = await backupLock.TryTakeAsync(cancellationToken);
        if (lease is null)
        {
            return Refused(BackupRefusal.Busy);
        }

        var started = false;
        try
        {
            var now = clock.GetUtcNow();
            await store.CloseAbandonedAsync(running, AbandonedError, now, cancellationToken);
            var run = request.Queued is { } queued ? Start(queued, snapshot, now) : New(request, snapshot, now);
            var refusal = request.Queued is null
                ? await store.TryAddRunningAsync(run, cancellationToken)
                : await TryStartQueuedAsync(run, cancellationToken);
            if (refusal is { } refused)
            {
                return Refused(refused);
            }

            started = true;
            return new BackupBeginResult(run, lease, null);
        }
        finally
        {
            if (!started)
            {
                await lease.DisposeAsync();
            }
        }
    }

    private static BackupBeginResult Refused(BackupRefusal refusal) => new(null, null, refusal);

    private static BackupRun New(BackupBeginRequest request, BackupConfig snapshot, DateTimeOffset now) => new(
        Guid.CreateVersion7(now), request.Trigger, BackupRunState.Running, request.ScheduledFor?.ToUniversalTime(), now, null,
        request.RequestedBy, snapshot.PassphraseGeneration, null, null, null, null, null, null, null, Host,
        BackupDestinationId.Of(snapshot.Destination));

    // A queued run keeps its id and who asked for it, and takes the rest from the process that runs it.
    private static BackupRun Start(BackupRun queued, BackupConfig snapshot, DateTimeOffset now) => queued with
    {
        State = BackupRunState.Running,
        StartedAt = now,
        PassphraseGeneration = snapshot.PassphraseGeneration,
        Host = Host,
        DestinationId = BackupDestinationId.Of(snapshot.Destination),
    };

    private async Task<BackupRefusal?> TryStartQueuedAsync(BackupRun run, CancellationToken cancellationToken)
    {
        var queue = store as IQueuedBackupRunStore
            ?? throw new InvalidOperationException("Only an IQueuedBackupRunStore can start a queued run.");
        return await queue.TryStartQueuedAsync(run, cancellationToken) ? null : BackupRefusal.Busy;
    }
}
