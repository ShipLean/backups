namespace ShipLean.Backups.Job;

internal static class RunSearch
{
    // The newest run started after since that is wanted, or null. Failed runs pile up while something is wrong, so it
    // reads further back until it finds one, passes that time or has read them all.
    public static async Task<BackupRun?> NewestAsync(
        this IBackupRunStore store, Func<BackupRun, bool> wanted, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var count = 100;
        while (true)
        {
            var recent = await store.RecentAsync(count, cancellationToken);
            var newest = recent.FirstOrDefault(run => run.StartedAt > since && wanted(run));
            if (newest is not null || recent.Count < count || recent[^1].StartedAt <= since || count == int.MaxValue)
            {
                return newest;
            }

            count = (int)Math.Min(count * 10L, int.MaxValue);
        }
    }
}
