namespace ShipLean.Backups.Job;

// Asked before each thing a run does that only the holder of the lock may do. A lock can be gone before its loss check
// has noticed, and finding out can fail with whatever the database throws: any failure to confirm it counts as lost.
internal static class LeaseCheck
{
    public static async Task HoldAsync(this IBackupLease lease, CancellationToken cancellationToken)
    {
        try
        {
            await lease.EnsureHeldAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not BackupLeaseLostException && !cancellationToken.IsCancellationRequested)
        {
            throw new BackupLeaseLostException("The backup lock could not be confirmed.", exception);
        }
    }
}
