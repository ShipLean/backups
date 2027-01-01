namespace ShipLean.Backups.Rules;

// The health line, first match wins: NotConfigured (nothing saved), WaitingForWorker (the newest run has been queued
// for over 5 minutes), Running (a run holds the lock), Failing (the last finished run failed), Overdue (enabled, and an
// occurrence came and went over an hour ago with no success since, or the schedule has no next time at all), NeverRun (no
// success yet), Ok. A Running row whose
// lock is free belongs to a process that stopped: it counts as a failed run, as the next start will mark it abandoned.
// A run that was queued more recently says nothing yet, so the run before it decides.
public static class BackupHealthRule
{
    public static readonly TimeSpan Grace = TimeSpan.FromHours(1);
    public static readonly TimeSpan QueueGrace = TimeSpan.FromMinutes(5);

    // recent: newest first, without Skipped rows, as RecentAsync gives them. lockHeld: some process holds the backup lock.
    // The overdue clock starts at the later of the last save and the last success, so a schedule that was just saved
    // (or changed) is not overdue for occurrences before it.
    public static BackupHealth Compute(
        BackupScheduleState? settings,
        IReadOnlyList<BackupRun> recent,
        bool lockHeld,
        BackupRun? lastSuccess,
        IBackupCron cron,
        DateTimeOffset now)
    {
        if (settings is null)
        {
            return BackupHealth.NotConfigured;
        }
        if (recent.Count > 0 && recent[0].State == BackupRunState.Queued && now - recent[0].StartedAt > QueueGrace)
        {
            return BackupHealth.WaitingForWorker;
        }
        var started = recent.Where(r => r.State != BackupRunState.Queued).ToList();
        var newest = started.Count > 0 ? started[0] : null;
        if (newest is { State: BackupRunState.Running } && lockHeld)
        {
            return BackupHealth.Running;
        }
        var lastFinished = started.FirstOrDefault(r => r.State != BackupRunState.Running || !lockHeld);
        if (lastFinished is { State: BackupRunState.Failed or BackupRunState.Running })
        {
            return BackupHealth.Failing;
        }
        if (settings.Enabled)
        {
            var since = lastSuccess is null || lastSuccess.StartedAt < settings.UpdatedAt ? settings.UpdatedAt : lastSuccess.StartedAt;
            // No next time: the schedule can't be read or never comes, so no backup will start by itself.
            if (cron.Next(settings.Cron, since) is not { } due || due + Grace <= now)
            {
                return BackupHealth.Overdue;
            }
        }
        return lastSuccess is null ? BackupHealth.NeverRun : BackupHealth.Ok;
    }
}
