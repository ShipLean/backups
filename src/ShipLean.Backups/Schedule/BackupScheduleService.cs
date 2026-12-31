using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ShipLean.Backups.Runs;

namespace ShipLean.Backups.Schedule;

// The cron schedule. Every instance runs it; the store makes each occurrence start once. Each tick reads the saved config.
// When it is enabled, the next occurrence is due after the later of the schedule's cursor
// (IBackupRunStore.LatestOccurrenceAsync) and the last save, so a changed cron takes effect at once and a fresh schedule
// never runs occurrences from before it was saved. A due occurrence is requested from the trigger that starts runs in this
// process. Busy (another run holds the lock) retries the same occurrence every 5 minutes until the next one has come; it is
// then recorded as skipped, which moves the cursor on every instance. OccurrenceTaken (another instance has it) moves on.
// Otherwise it sleeps until the next occurrence, and at most a minute, so a save is noticed within a minute.
// A cursor later than now was recorded by a clock that was ahead. The schedule then counts from when it noticed, in memory,
// since waiting for that date would stop backups without a word.
// Every tick, also with the schedule off, first looks for runs whose process is gone (AbandonedRuns).
// Test hosts remove it, so no test runs a backup it didn't ask for.
public sealed class BackupScheduleService(
    IBackupConfigReader configs,
    IBackupRunStore store,
    InProcessBackupTrigger trigger,
    AbandonedRuns abandoned,
    IBackupCron cron,
    TimeProvider clock,
    ILogger<BackupScheduleService> logger) : IHostedService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan BusyRetry = TimeSpan.FromMinutes(5);

    private static readonly string Host = Dns.GetHostName();

    private CancellationTokenSource? _stopping;
    private Task _loop = Task.CompletedTask;
    // The settings whose cron was already reported as never coming.
    private (DateTimeOffset UpdatedAt, string Cron)? _warned;
    // Set while the cursor is ahead of the clock: what the schedule counts from instead.
    private DateTimeOffset? _countFrom;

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

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private async Task RunAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                await abandoned.LookAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception failed)
            {
                ReportLook(failed);
            }
            try
            {
                wait = await TickAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception failed)
            {
                Report(failed);
                wait = PollInterval;
            }
            try
            {
                await Task.Delay(wait, clock, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    // One look at the schedule: starts or skips what is due, and returns how long to sleep.
    private async Task<TimeSpan> TickAsync(CancellationToken stopping)
    {
        if (await configs.ReadAsync(stopping) is not { Enabled: true } config)
        {
            return PollInterval;
        }
        DateTimeOffset? requested = null;
        DateTimeOffset? skippedLast = null;
        while (true)
        {
            var now = clock.GetUtcNow();
            var cursor = Cursor(await store.LatestOccurrenceAsync(stopping), config.UpdatedAt, now);
            if (cron.Next(config.Cron, cursor) is not { } due)
            {
                WarnNeverDue(config);
                return PollInterval;
            }
            if (now < due)
            {
                return Min(due - now, PollInterval);
            }
            if (due == requested)
            {
                // Started or taken, yet the cursor hasn't reached it: look again on the next tick rather than spin.
                return PollInterval;
            }
            var next = cron.Next(config.Cron, due);
            if (next is { } following && now >= following)
            {
                var skipped = LastMissed(config.Cron, due, following, now);
                if (skipped == skippedLast)
                {
                    // Recorded, yet the cursor hasn't moved past it: look again on the next tick rather than spin.
                    return PollInterval;
                }
                skippedLast = skipped;
                await store.RecordSkippedAsync(Skipped(skipped, now), stopping);
                MoveOn(skipped);
                logger.LogWarning("Scheduled backups from {Due:O} to {Skipped:O} were skipped: another backup held the lock, or no instance was running", due, skipped);
                continue;
            }
            requested = due;
            var result = await trigger.RequestAsync(BackupTriggerKind.Scheduled, null, due, stopping);
            switch (result.Refusal)
            {
                case null:
                    MoveOn(due);
                    logger.LogInformation("Scheduled backup {RunId} for {Due:O} started", result.Run?.Id, due);
                    break;
                case BackupRefusal.OccurrenceTaken:
                    MoveOn(due);
                    break;
                case BackupRefusal.NotConfigured or BackupRefusal.Stopping:
                    // The settings went away since this tick read them, or the host is stopping.
                    return PollInterval;
                case BackupRefusal.Busy:
                    return next is { } nextDue ? Min(BusyRetry, nextDue - now) : BusyRetry;
                default:
                    throw new InvalidOperationException($"Unknown backup refusal {result.Refusal}.");
            }
        }
    }

    // The later of the last occurrence recorded and the last save. A minute of difference between instances' clocks is
    // normal and is left as it is.
    private DateTimeOffset Cursor(DateTimeOffset? latest, DateTimeOffset savedAt, DateTimeOffset now)
    {
        var recorded = latest is { } occurrence && occurrence > savedAt ? occurrence : savedAt;
        var limit = now + PollInterval;
        if (recorded <= limit)
        {
            _countFrom = null;
            return recorded;
        }
        if (_countFrom is null)
        {
            // From the save, so that an occurrence missed while the app was down is still made up; one that has a row
            // already is not run again. A save that is itself ahead says nothing, and only saving again helps.
            _countFrom = savedAt <= limit ? savedAt : now;
            logger.LogWarning(
                "A backup or a save is recorded at {Recorded:O}, later than now: a clock was ahead. The schedule goes on without it. Save the backup settings again if they were saved while the clock was ahead", recorded);
        }
        // A later save made with the clock right still wins.
        return savedAt <= limit && savedAt > _countFrom.Value ? savedAt : _countFrom.Value;
    }

    private void MoveOn(DateTimeOffset handled)
    {
        if (_countFrom is not null)
        {
            _countFrom = handled;
        }
    }

    private static BackupRun Skipped(DateTimeOffset occurrence, DateTimeOffset now) => new(
        Guid.CreateVersion7(now), BackupTriggerKind.Scheduled, BackupRunState.Skipped, occurrence, now, now, null, 0, null, null,
        null, null, null, null, null, Host, null);

    // Once for each save: the cron can't be read, or names a day that never comes. Health reports it as overdue.
    private void WarnNeverDue(BackupConfig config)
    {
        if (_warned != (config.UpdatedAt, config.Cron))
        {
            _warned = (config.UpdatedAt, config.Cron);
            logger.LogWarning("The backup schedule has no next run, so no scheduled backups start. Check the schedule in the backup settings");
        }
    }

    // due and following have both come. Walks on to the newest occurrence that has come and returns the one before it:
    // recording that one as skipped makes the newest the next due, so a long outage skips in one row and then runs once.
    private DateTimeOffset LastMissed(string cronText, DateTimeOffset due, DateTimeOffset following, DateTimeOffset now)
    {
        var missed = due;
        var newest = following;
        while (cron.Next(cronText, newest) is { } after && after <= now)
        {
            missed = newest;
            newest = after;
        }
        return missed;
    }

    // The type name only: the message of an exception the package doesn't know may hold a secret.
    private void Report(Exception failed) => logger.LogError("The backup schedule failed ({Error}); it tries again in a minute", failed.GetType().Name);

    private void ReportLook(Exception failed) => logger.LogError("Could not look for abandoned backup runs ({Error})", failed.GetType().Name);
}
