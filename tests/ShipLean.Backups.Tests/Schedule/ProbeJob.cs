using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Schedule;

// IBackupJob for the worker's scope: reports its start, waits at the probe's gate, then records success (or throws).
// The worker disposes its scope after the lease, so DisposeAsync reports a released lease.
public sealed class ProbeJob(JobProbe probe, InMemoryBackupRunStore store, TimeProvider clock) : IBackupJob, IDisposable, IAsyncDisposable
{
    private Guid _runId;

    public async Task RunAsync(BackupRun run, IBackupLease lease, BackupConfig snapshot, CancellationToken cancellationToken)
    {
        _runId = run.Id;
        probe.Started(run, snapshot);
        if (probe.Gate is { } gate)
        {
            await using (cancellationToken.Register(() => gate.TrySetCanceled(cancellationToken)))
            {
                await gate.Task;
            }
        }
        if (probe.Throw)
        {
            throw new InvalidOperationException("The probe job failed on purpose.");
        }
        await store.SucceedAsync(run.Id, new BackupOutcome(0, 0, 0), clock.GetUtcNow(), cancellationToken);
    }

    public void Dispose()
    {
        if (_runId != Guid.Empty)
        {
            probe.Ended(_runId);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return probe.ThrowOnDispose
            ? ValueTask.FromException(new InvalidOperationException("The probe scope failed to close on purpose."))
            : ValueTask.CompletedTask;
    }
}
