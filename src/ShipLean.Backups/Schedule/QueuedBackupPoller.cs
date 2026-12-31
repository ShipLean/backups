using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ShipLean.Backups.Schedule;

// The worker's side of QueuedBackupTrigger: every 2 seconds it looks for a Queued row and begins its run with the settings
// saved now. While another run holds the lock the row stays queued. A request whose settings are gone or can't be read is
// failed here, since nothing else would ever close its row.
public sealed class QueuedBackupPoller(
    IBackupConfigReader configs,
    IQueuedBackupRunStore store,
    InProcessBackupTrigger runs,
    TimeProvider clock,
    ILogger<QueuedBackupPoller> logger) : IHostedService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    public const string NotConfiguredError = "The backup settings are gone, so the run never began.";
    public const string SettingsUnreadableError = "The backup settings could not be read, so the run never began.";

    private CancellationTokenSource? _stopping;
    private Task _loop = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stopping = new CancellationTokenSource();
        // Run without the starter's execution context.
        using (ExecutionContext.SuppressFlow())
        {
            _loop = Task.Run(() => RunAsync(_stopping.Token), CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _stopping, null) is not { } stopping)
        {
            return;
        }
        await stopping.CancelAsync();
        await Task.WhenAny(_loop, Task.Delay(Timeout.Infinite, cancellationToken));
        if (_loop.IsCompleted)
        {
            stopping.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            // Started before the look, so the looks are 2 seconds apart however long each takes.
            var wait = Task.Delay(PollInterval, clock, stopping);
            try
            {
                await PollAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception failed)
            {
                Report("Could not start a queued backup; it tries again", failed);
                // A look that took longer than the interval to fail still waits before the next one.
                wait = Task.Delay(PollInterval, clock, stopping);
            }
            try
            {
                await wait;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    // One look. A refused start leaves the row queued for a later one.
    private async Task PollAsync(CancellationToken stopping)
    {
        if (await store.NextQueuedAsync(stopping) is not { } queued)
        {
            return;
        }
        BackupConfig? snapshot;
        try
        {
            snapshot = await configs.ReadAsync(stopping);
        }
        catch (Exception failed) when (!stopping.IsCancellationRequested)
        {
            Report("Could not read the backup settings, so a queued run is failed", failed);
            await store.FailQueuedAsync(queued.Id, SettingsUnreadableError, clock.GetUtcNow(), CancellationToken.None);
            return;
        }
        if (snapshot is null)
        {
            await store.FailQueuedAsync(queued.Id, NotConfiguredError, clock.GetUtcNow(), CancellationToken.None);
            return;
        }
        await runs.BeginAsync(new BackupBeginRequest(BackupTriggerKind.Manual, queued.RequestedBy, null, queued), snapshot, stopping);
    }

    // The type name only: the message of an exception the package doesn't know may hold a secret.
    private void Report(string what, Exception failed) => logger.LogError("{What} ({Error})", what, failed.GetType().Name);
}
