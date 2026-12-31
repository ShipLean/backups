using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ShipLean.Backups.Schedule;

// Runs the runs that have begun, one at a time: IBackupJob in a scope of its own, under the run's lease, which it always
// disposes. The job records its own outcome; a job that throws anyway has its row failed here. The scope outlives the
// lease, so everything the job resolved is disposed after the lock is released. Test hosts keep the worker, so Back up now
// runs there too (only the schedule is removed).
public sealed class BackupWorker(BackupQueue queue, IServiceScopeFactory scopes, IBackupRunStore store, TimeProvider clock, ILogger<BackupWorker> logger) : IHostedService
{
    public const string JobThrewError = "The backup stopped on an unexpected error. The server log has the details.";
    public const string StoppedError = "The instance stopped during the backup.";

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
        queue.Close();
        await stopping.CancelAsync();
        await Task.WhenAny(_loop, Task.Delay(Timeout.Infinite, cancellationToken));
        if (_loop.IsCompleted)
        {
            stopping.Dispose();
        }
        // Started but never picked up: close each row and release its lease.
        while (queue.TryRead(out var left))
        {
            await using (left.Lease)
            {
                await FailQuietlyAsync(left.Run.Id, StoppedError);
            }
        }
    }

    private async Task RunAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            BackupRunRequest request;
            try
            {
                request = await queue.ReadAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (ChannelClosedException)
            {
                // StopAsync closes the queue before it cancels, so an idle worker ends here.
                return;
            }
            try
            {
                await RunOneAsync(request, stopping);
            }
            catch (Exception failed)
            {
                // The job's scope or the lease failed to close. The next run must still start.
                Report("Could not clean up after a backup run", request.Run.Id, failed);
            }
        }
    }

    private async Task RunOneAsync(BackupRunRequest request, CancellationToken stopping)
    {
        var runId = request.Run.Id;
        await using var scope = scopes.CreateAsyncScope();
        await using (request.Lease)
        {
            try
            {
                await scope.ServiceProvider.GetRequiredService<IBackupJob>().RunAsync(request.Run, request.Lease, request.Snapshot, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                ReportCutShort(runId);
                await FailQuietlyAsync(runId, StoppedError);
            }
            catch (Exception failed)
            {
                Report("A backup run threw and is recorded as failed", runId, failed);
                await FailQuietlyAsync(runId, JobThrewError);
            }
        }
    }

    // A row the job already finished stays as it is (FailAsync returns false). A store error here is only logged: the
    // next start marks a row still Running as abandoned.
    private async Task FailQuietlyAsync(Guid runId, string error)
    {
        try
        {
            await store.FailAsync(runId, error, clock.GetUtcNow(), CancellationToken.None);
        }
        catch (Exception failed)
        {
            Report("Could not record a backup run as failed", runId, failed);
        }
    }

    // The type name only: the message of an exception the package doesn't know may hold a secret.
    private void Report(string what, Guid runId, Exception failed)
        => logger.LogError("{What}: run {RunId} ({Error})", what, runId, failed.GetType().Name);

    private void ReportCutShort(Guid runId) => logger.LogWarning("Backup run {RunId} was cut short: the instance is stopping", runId);
}
