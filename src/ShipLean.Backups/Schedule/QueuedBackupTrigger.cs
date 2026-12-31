using System.Net;
namespace ShipLean.Backups.Schedule;

// Back up now where the worker is another process: it only adds a Queued row, which QueuedBackupPoller there picks up.
public sealed class QueuedBackupTrigger(IBackupConfigReader configs, IQueuedBackupRunStore store, TimeProvider clock) : IBackupTrigger
{
    private static readonly string Host = Dns.GetHostName();

    // Only a person's request is queued: the schedule starts its runs in the worker itself.
    public async Task<BackupTriggerResult> RequestAsync(BackupTriggerKind kind, string? requestedBy, DateTimeOffset? scheduledFor, CancellationToken cancellationToken)
    {
        if (kind != BackupTriggerKind.Manual)
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only a manual run can be queued.");
        }
        if (await configs.ReadAsync(cancellationToken) is not { } config)
        {
            return new BackupTriggerResult(null, BackupRefusal.NotConfigured);
        }
        var now = clock.GetUtcNow();
        // The worker reads the settings again when it starts the run, and records what it used.
        var run = new BackupRun(
            Guid.CreateVersion7(now), BackupTriggerKind.Manual, BackupRunState.Queued, null, now, null, requestedBy,
            config.PassphraseGeneration, null, null, null, null, null, null, null, Host,
            BackupDestinationId.Of(config.Destination));
        return await store.TryAddQueuedAsync(run, cancellationToken)
            ? new BackupTriggerResult(run, null)
            : new BackupTriggerResult(null, BackupRefusal.Busy);
    }
}
