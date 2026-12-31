using Microsoft.Extensions.Logging;

namespace ShipLean.Backups.Schedule;

// Starts a run in this process: reads the config once, begins the run with that snapshot and queues both for BackupWorker.
// The caller gets the run's row as it started (Running) and never waits for the job.
public sealed class InProcessBackupTrigger(
    IBackupConfigReader configs,
    IBackupRunCoordinator coordinator,
    IBackupRunStore store,
    BackupQueue queue,
    TimeProvider clock,
    ILogger<InProcessBackupTrigger> logger) : IBackupTrigger
{
    public const string WorkerStoppedError = "The backup worker had stopped, so the run never began.";

    public async Task<BackupTriggerResult> RequestAsync(BackupTriggerKind kind, string? requestedBy, DateTimeOffset? scheduledFor, CancellationToken cancellationToken)
    {
        if (await configs.ReadAsync(cancellationToken) is not { } snapshot)
        {
            return new BackupTriggerResult(null, BackupRefusal.NotConfigured);
        }
        return await BeginAsync(new BackupBeginRequest(kind, requestedBy, scheduledFor), snapshot, cancellationToken);
    }

    // Also how QueuedBackupPoller starts a queued run.
    public async Task<BackupTriggerResult> BeginAsync(BackupBeginRequest request, BackupConfig snapshot, CancellationToken cancellationToken)
    {
        var begun = await coordinator.BeginAsync(request, snapshot, cancellationToken);
        if (begun is not { Run: { } run, Lease: { } lease })
        {
            return new BackupTriggerResult(null, begun.Refusal);
        }
        if (queue.TryEnqueue(new BackupRunRequest(run, lease, snapshot)))
        {
            return new BackupTriggerResult(run, null);
        }
        // The host is stopping: nothing will run it, so close the row now rather than leave it to read as abandoned.
        await using (lease)
        {
            try
            {
                await store.FailAsync(run.Id, WorkerStoppedError, clock.GetUtcNow(), CancellationToken.None);
            }
            catch (Exception failed)
            {
                Report(run.Id, failed);
            }
        }
        return new BackupTriggerResult(null, BackupRefusal.Stopping);
    }

    // The type name only: the message of an exception the package doesn't know may hold a secret.
    private void Report(Guid runId, Exception failed)
        => logger.LogError("Could not record backup run {RunId} as failed ({Error})", runId, failed.GetType().Name);
}
