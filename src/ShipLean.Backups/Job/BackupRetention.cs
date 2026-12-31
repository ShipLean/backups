using Microsoft.Extensions.Logging;

namespace ShipLean.Backups.Job;

// What a run deletes once its database object is recorded: this destination's backups beyond the number to keep, and,
// after a successful run, file copies of passphrase generations no backup needs any more. It deletes only when it can see
// that the list it works from is the right one; in any doubt it deletes nothing and a later run tries again. Nothing it
// does changes the run's result, and it never throws.
internal sealed partial class BackupRetention(
    IBackupRunStore store,
    IBackupFileCopier copier,
    BackupObjectNames names,
    TimeProvider time,
    ILogger<BackupRetention> logger,
    IBackupFileSource? source = null)
{
    // False when the newest complete backup is not where the log says, so nothing at all may be deleted.
    public async Task<bool> PruneAsync(
        BackupRun run, IBackupLease lease, BackupConfig snapshot, IBackupDestination destination, string key, CancellationToken cancellationToken)
    {
        if (snapshot.KeepCount < 1)
        {
            logger.LogWarning(
                "Backup run {RunId} pruned nothing: the number of backups to keep is {KeepCount}, and it must be at least 1", run.Id, snapshot.KeepCount);
            return true;
        }

        if (run.DestinationId is not { } destinationId)
        {
            logger.LogWarning("Backup run {RunId} pruned nothing: it has no destination id", run.Id);
            return true;
        }

        if (await ListRunsAsync(run.Id, destination, snapshot.Destination.Prefix, key, cancellationToken) is not { } listed)
        {
            return true;
        }

        IReadOnlyList<BackupRun> claimed;
        try
        {
            // The claim keeps the newest complete backup, which is worth nothing when its object is gone: an older one
            // may be the last that is really there.
            var complete = await store.NewestAsync(
                r => r.State == BackupRunState.Succeeded && r.DestinationId == destinationId && r.DatabaseObjectKey is not null && r.PrunedAt is null,
                DateTimeOffset.MinValue,
                cancellationToken);
            if (complete?.DatabaseObjectKey is { } kept && !listed.Contains(kept, StringComparer.Ordinal))
            {
                logger.LogWarning(
                    "Backup run {RunId} deleted nothing: the newest complete backup {Key} is not at the destination", run.Id, kept);
                return false;
            }

            await lease.HoldAsync(cancellationToken);
            claimed = await store.ClaimPruneAsync(destinationId, snapshot.KeepCount, time.GetUtcNow(), cancellationToken);
        }
        catch (Exception exception)
        {
            LogClaimFailed(WithheldException.Loggable(exception), run.Id);
            return true;
        }

        for (var index = 0; index < claimed.Count; index++)
        {
            try
            {
                await lease.HoldAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                LogDeletesStopped(
                    WithheldException.Loggable(exception), run.Id, string.Join(", ", claimed.Skip(index).Select(r => r.DatabaseObjectKey)));
                return true;
            }

            await DeleteAsync(destination, snapshot.Destination.Prefix, claimed[index], key, cancellationToken);
        }

        return true;
    }

    public async Task RemoveUnusedGenerationsAsync(
        BackupRun run, IBackupLease lease, BackupConfig snapshot, IBackupDestination destination, string key, int filesMissing,
        CancellationToken cancellationToken)
    {
        // Without the files in this backup, an older generation may hold the only copies of them.
        if (source is not { Rules: { RemoveUnusedGenerations: true, Mode: FileCopyMode.OneObjectPerFile } }
            || !snapshot.IncludeFiles
            || snapshot.KeepCount < 1)
        {
            return;
        }

        if (filesMissing > 0)
        {
            logger.LogWarning(
                "Backup run {RunId} removed no old file copies: {Missing} files could not be read, and an old copy may be the only one", run.Id, filesMissing);
            return;
        }

        var prefix = snapshot.Destination.Prefix;
        // Listed again, after the pruning: a backup whose delete failed is still there and still needs its files.
        if (await ListRunsAsync(run.Id, destination, prefix, key, cancellationToken) is not { } objects)
        {
            return;
        }

        var kept = new HashSet<int>();
        foreach (var objectKey in objects)
        {
            if (!names.TryParseRun(prefix, objectKey, out var generation))
            {
                logger.LogWarning(
                    "Backup run {RunId} removed no old file copies: {Key} is not a backup name, so it may need any of them", run.Id, objectKey);
                return;
            }

            kept.Add(generation);
        }

        try
        {
            await lease.HoldAsync(cancellationToken);
            var removed = await copier.RemoveUnusedGenerationsAsync(destination, prefix, snapshot.PassphraseGeneration, kept, cancellationToken);
            logger.LogInformation("Backup run {RunId} removed {Removed} file copies that no backup needs", run.Id, removed);
        }
        catch (Exception exception)
        {
            LogRemovalFailed(WithheldException.Loggable(exception), run.Id);
        }
    }

    // Every object under database/, or null when the list can't be trusted: it failed, or it leaves out the object this
    // run has just written, as when a drive went away or a listing is stale.
    private async Task<IReadOnlyList<string>?> ListRunsAsync(
        Guid runId, IBackupDestination destination, string prefix, string key, CancellationToken cancellationToken)
    {
        var keys = new List<string>();
        try
        {
            await foreach (var found in destination.ListAsync(BackupObjectNames.RunPrefix(prefix), cancellationToken).WithCancellation(cancellationToken))
            {
                keys.Add(found.Key);
            }
        }
        catch (Exception exception)
        {
            LogListFailed(WithheldException.Loggable(exception), runId);
            return null;
        }

        if (!keys.Contains(key, StringComparer.Ordinal))
        {
            logger.LogWarning("Backup run {RunId} deleted nothing: the list of backups does not show {Key}, which it has just written", runId, key);
            return null;
        }

        return keys;
    }

    private async Task DeleteAsync(
        IBackupDestination destination, string prefix, BackupRun old, string current, CancellationToken cancellationToken)
    {
        if (old.DatabaseObjectKey is not { } key)
        {
            logger.LogWarning("Pruned backup run {RunId} has no database object to delete", old.Id);
            return;
        }

        // A row names what it likes: only a backup under this destination's prefix is deleted, and never the one just
        // made, which a clock that stepped back can sort as the oldest.
        if (key == current || !names.TryParseRun(prefix, key, out _))
        {
            logger.LogWarning("Did not delete {Key} of pruned backup run {RunId}: it is not an older backup of this destination", key, old.Id);
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await destination.DeleteAsync(key, cancellationToken);
        }
        catch (Exception exception)
        {
            LogPruneDeleteFailed(WithheldException.Loggable(exception), key, old.Id);
            return;
        }

        logger.LogInformation("Pruned backup {Key} of run {RunId}", key, old.Id);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "No older backups were pruned after backup run {RunId}: claiming them failed")]
    private partial void LogClaimFailed(Exception exception, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup run {RunId} could not remove the old file copies")]
    private partial void LogRemovalFailed(Exception exception, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup run {RunId} deleted nothing: the backups could not be listed")]
    private partial void LogListFailed(Exception exception, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete old backup {Key} of run {RunId}; its run is marked pruned, so delete it by hand")]
    private partial void LogPruneDeleteFailed(Exception exception, string key, Guid runId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Backup run {RunId} stopped deleting old backups without the lock; their runs are marked pruned, so delete these by hand: {Keys}")]
    private partial void LogDeletesStopped(Exception exception, Guid runId, string keys);
}
