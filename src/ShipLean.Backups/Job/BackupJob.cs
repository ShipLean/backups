using Microsoft.Extensions.Logging;

namespace ShipLean.Backups.Job;

// One backup run: write the database (and what goes with it) through the encryptor into a temporary file, upload it,
// record it, copy the files when they are stored one by one, record the outcome, then delete what is no longer needed.
// Every step runs under a token linked to lease.Lost. It never reads the config (snapshot is the run's) and never throws:
// a failure is recorded with FailAsync, with a message that holds no secret.
//
// The order matters. A row names its object as soon as it is uploaded, so a run that fails or dies after that leaves a
// backup that can be restored and pruned; before that it leaves nothing, or at worst an object no row names.
internal sealed partial class BackupJob(
    BackupsOptions options,
    IBackupRunStore store,
    IBackupDestinationFactory destinations,
    IBackupFileCopier copier,
    BackupRunWriter writer,
    BackupRetention retention,
    BackupObjectNames names,
    BackupTempFiles tempFiles,
    BackupJobMetrics metrics,
    IEnumerable<IBackupObserver> observers,
    TimeProvider time,
    ILogger<BackupJob> logger,
    IBackupFileSource? source = null) : IBackupJob
{
    public const string LeaseLostError = "Stopped: the backup lease was lost, so another instance may be running a backup.";

    private const string SetupStep = "The destination could not be set up";
    private const string TempFileStep = "The temporary file could not be created";
    private const string UploadStep = "The upload failed";
    private const string CheckStep = "Checking the stored backup failed";
    private const string RecordStep = "Recording the run failed";
    private const string DriveGone =
        "The folder holds none of the earlier backups, so the drive may not be mounted. "
        + "Check it, or save the backup settings again to accept an empty folder.";

    // Long enough for a slow database or bucket, short enough that a stopping app isn't held up for long.
    private static readonly TimeSpan AfterUploadLimit = TimeSpan.FromSeconds(30);

    private string ShutdownError => $"Stopped: {options.DisplayName} shut down during the run.";

    public async Task RunAsync(BackupRun run, IBackupLease lease, BackupConfig snapshot, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Lost);
        var token = linked.Token;
        var step = SetupStep;
        var succeeded = false;
        // Set once the row names the uploaded object.
        string? recorded = null;
        IBackupDestination? destination = null;
        try
        {
            logger.LogInformation("Backup run {RunId} started, writing to {Destination}", run.Id, snapshot.Destination);
            SweepTemporaryFiles();
            destination = destinations.Create(snapshot.Destination);
            var prefix = snapshot.Destination.Prefix;
            // The lock may have gone between being taken and now.
            await lease.HoldAsync(token);
            var key = names.Run(prefix, run.StartedAt, run.Id, snapshot.PassphraseGeneration, writer.Extension);
            if (await IsDriveGoneAsync(run, snapshot, destination, key, token))
            {
                throw new BackupDestinationException(DriveGone);
            }

            BackupOutcome files;
            long bytes;
            step = TempFileStep;
            await using (var temp = tempFiles.Create())
            {
                files = await writer.WriteAsync(temp, snapshot, name => step = name, token);
                step = UploadStep;
                token.ThrowIfCancellationRequested();
                await lease.HoldAsync(token);
                bytes = temp.Length;
                temp.Position = 0;
                await destination.PutAsync(key, temp, token);
            }

            step = SetupStep;
            await CheckDriveStayedAsync(run, snapshot, destination, key);
            step = RecordStep;
            if (!await RecordDatabaseAsync(run.Id, key, bytes))
            {
                logger.LogWarning("Backup run {RunId} was closed by another instance after it uploaded {Key}, so it is deleted", run.Id, key);
                await DeleteUnrecordedAsync(destination, key);
                return;
            }

            recorded = key;
            if (snapshot.IncludeFiles && source?.Rules.Mode != FileCopyMode.InRunArchive)
            {
                step = $"Copying the {options.FilesName} failed";
                await lease.HoldAsync(token);
                var copies = await copier.CopyAsync(destination, prefix, snapshot.PassphraseGeneration, snapshot.Passphrase, token);
                files = new BackupOutcome(copies.Copied, copies.Bytes, copies.Missing);
            }

            // A success promises a backup that is stored, and the drive may have gone since the upload.
            step = CheckStep;
            token.ThrowIfCancellationRequested();
            if (!await destination.ExistsAsync(key, token))
            {
                throw new BackupDestinationException($"The backup {key} is no longer at the destination.");
            }

            step = RecordStep;
            await lease.HoldAsync(token);
            // The new backup counts before anything old is removed.
            succeeded = await store.SucceedAsync(run.Id, files, time.GetUtcNow(), token);
            if (!succeeded)
            {
                logger.LogWarning("Backup run {RunId} uploaded {Key} but was no longer running when it finished, so nothing was pruned", run.Id, key);
                return;
            }

            logger.LogInformation(
                "Backup run {RunId} succeeded: {Key}, {Bytes} bytes, {Copied} files copied, {Missing} missing",
                run.Id, key, bytes, files.FilesCopied, files.FilesMissing);
            if (await retention.PruneAsync(run, lease, snapshot, destination, key, token))
            {
                await retention.RemoveUnusedGenerationsAsync(run, lease, snapshot, destination, key, files.FilesMissing, token);
            }
        }
        catch (Exception exception)
        {
            var closed = await RecordFailureAsync(run.Id, Describe(step, exception, lease, cancellationToken), exception);
            // A backup whose files failed still takes a place among those kept, or failing nights would fill the bucket.
            if (closed && recorded is not null && destination is not null)
            {
                await retention.PruneAsync(run, lease, snapshot, destination, recorded, token);
            }
        }
        finally
        {
            Report(run, snapshot, succeeded);
            await DisposeAsync(destination, run.Id);
        }
    }

    // A killed process leaves temporary files behind. Failing to remove them is no reason to make no backup.
    private void SweepTemporaryFiles()
    {
        try
        {
            tempFiles.SweepOld();
        }
        catch (Exception exception)
        {
            LogSweepFailed(WithheldException.Loggable(exception));
        }
    }

    // A network drive that isn't mounted leaves an empty folder, and a backup into it would fill the local disk and report
    // success. The drive is gone when the log has a complete backup here since the settings were saved, it is missing and
    // there is no other but this run's own. A failed run doesn't count: its object may never have been on the drive, and
    // every later run would fail on a healthy one. Saving the settings again accepts an empty folder.
    private async Task<bool> IsDriveGoneAsync(
        BackupRun run, BackupConfig snapshot, IBackupDestination destination, string own, CancellationToken cancellationToken)
    {
        if (snapshot.Destination.Provider != BackupDestinationConfig.FolderProvider)
        {
            return false;
        }

        var earlier = await store.NewestAsync(
            r => r.Id != run.Id && r.State == BackupRunState.Succeeded && r.DestinationId == run.DestinationId
                && r.DatabaseObjectKey is not null && r.PrunedAt is null,
            snapshot.UpdatedAt,
            cancellationToken);
        if (earlier?.DatabaseObjectKey is not { } key || await destination.ExistsAsync(key, cancellationToken))
        {
            return false;
        }

        var listed = destination.ListAsync(BackupObjectNames.RunPrefix(snapshot.Destination.Prefix), cancellationToken);
        await using var others = listed.Where(found => found.Key != own).GetAsyncEnumerator(cancellationToken);
        return !await others.MoveNextAsync();
    }

    // The drive can go during a long dump, and a row for an object on the local disk would make every later run look
    // there and find it. So the check is made again before the object is recorded, under a token of its own like the
    // record itself. When it can't be made the object stays unrecorded.
    private async Task CheckDriveStayedAsync(BackupRun run, BackupConfig snapshot, IBackupDestination destination, string key)
    {
        using var limit = new CancellationTokenSource(AfterUploadLimit, time);
        var gone = false;
        var answered = false;
        try
        {
            gone = await IsDriveGoneAsync(run, snapshot, destination, key, limit.Token);
            answered = true;
        }
        finally
        {
            if (!answered)
            {
                logger.LogWarning("Backup run {RunId} could not check the folder, so {Key} is left where it is and no run names it", run.Id, key);
            }
        }

        if (gone)
        {
            await DeleteUnrecordedAsync(destination, key);
            throw new BackupDestinationException(DriveGone);
        }
    }

    // Without asking for the lock, as is deleting an object no run names and recording a failure: each is safe when it
    // comes late. Under a token of its own: the object is up, and losing the lock or a shutdown must not stop its row from naming it.
    // False when another instance has closed the run. When it throws the row may or may not have been written, so the
    // object stays: a leftover file costs space, a row without its file costs a backup.
    private async Task<bool> RecordDatabaseAsync(Guid runId, string key, long bytes)
    {
        using var limit = new CancellationTokenSource(AfterUploadLimit, time);
        var written = false;
        var answered = false;
        try
        {
            written = await store.RecordDatabaseAsync(runId, key, bytes, limit.Token);
            answered = true;
        }
        finally
        {
            if (!answered)
            {
                logger.LogWarning("Backup run {RunId} could not record its backup, so {Key} is left where it is; no run may name it", runId, key);
            }
        }

        return written;
    }

    private async Task DeleteUnrecordedAsync(IBackupDestination destination, string key)
    {
        using var limit = new CancellationTokenSource(AfterUploadLimit, time);
        try
        {
            await destination.DeleteAsync(key, limit.Token);
        }
        catch (Exception exception)
        {
            LogDeleteFailed(WithheldException.Loggable(exception), key);
        }
    }

    // Only messages the contracts promise are secret-free (and IOException's, which name a path) are kept; anything else is
    // named by its type. A failure to close a stream can replace the first exception, so cancellation is read from the tokens.
    private string Describe(string step, Exception exception, IBackupLease lease, CancellationToken cancellationToken)
    {
        if (lease.Lost.IsCancellationRequested || exception is BackupLeaseLostException)
        {
            return LeaseLostError;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ShutdownError;
        }

        return WithheldException.IsTrusted(exception)
            ? $"{step}: {exception.Message}"
            : $"{step} ({exception.GetType().Name}).";
    }

    // True when this call closed the row.
    private async Task<bool> RecordFailureAsync(Guid runId, string error, Exception exception)
    {
        logger.LogError(WithheldException.Loggable(exception), "Backup run {RunId} failed: {Error}", runId, error);
        try
        {
            var closed = await store.FailAsync(runId, error, time.GetUtcNow(), CancellationToken.None);
            if (!closed)
            {
                logger.LogWarning("Backup run {RunId} was no longer running when its failure was recorded", runId);
            }

            return closed;
        }
        catch (Exception recording)
        {
            LogRecordingFailed(WithheldException.Loggable(recording), runId);
            return false;
        }
    }

    private void Report(BackupRun run, BackupConfig snapshot, bool succeeded)
    {
        metrics.RunFinished(succeeded);
        var finished = new BackupRunFinished(run.Id, run.Trigger, snapshot.Destination.Provider, succeeded, run.StartedAt, time.GetUtcNow());
        foreach (var observer in observers)
        {
            try
            {
                observer.RunFinished(finished);
            }
            catch (Exception exception)
            {
                LogObserverFailed(WithheldException.Loggable(exception), run.Id);
            }
        }
    }

    private async Task DisposeAsync(IBackupDestination? destination, Guid runId)
    {
        if (destination is null)
        {
            return;
        }

        try
        {
            await destination.DisposeAsync();
        }
        catch (Exception exception)
        {
            LogCloseFailed(WithheldException.Loggable(exception), runId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Old temporary backup files could not be removed")]
    private partial void LogSweepFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete {Key}, which no run names; delete it by hand")]
    private partial void LogDeleteFailed(Exception exception, string key);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not record the failure of backup run {RunId}")]
    private partial void LogRecordingFailed(Exception exception, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An observer of backup run {RunId} failed")]
    private partial void LogObserverFailed(Exception exception, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The destination of backup run {RunId} could not be closed")]
    private partial void LogCloseFailed(Exception exception, Guid runId);
}
