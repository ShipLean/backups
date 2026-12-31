namespace ShipLean.Backups.Testing.Runs;

// The run log in memory, for tests of code that uses one. It passes both store contracts.
public sealed class InMemoryBackupRunStore : IQueuedBackupRunStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, BackupRun> _rows = [];
    private readonly Dictionary<string, Exception> _failures = [];

    // Every row, Skipped ones included, in no particular order.
    public IReadOnlyList<BackupRun> Rows
    {
        get
        {
            lock (_gate)
            {
                return [.. _rows.Values];
            }
        }
    }

    // Makes the named method, such as nameof(IBackupRunStore.SucceedAsync), throw and change nothing until Recover.
    public void ThrowOn(string method, Exception exception)
    {
        lock (_gate)
        {
            _failures[method] = exception;
        }
    }

    public void Recover(string method)
    {
        lock (_gate)
        {
            _failures.Remove(method);
        }
    }

    public Task<IReadOnlyList<Guid>> RunningAsync(CancellationToken cancellationToken) =>
        Do<IReadOnlyList<Guid>>(nameof(RunningAsync), cancellationToken, () =>
            [.. _rows.Values.Where(r => r.State == BackupRunState.Running).Select(r => r.Id)]);

    public Task<int> CloseAbandonedAsync(IReadOnlyList<Guid> ids, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        Do(nameof(CloseAbandonedAsync), cancellationToken, () =>
            ids.Count(id => Change(id, BackupRunState.Running, r => r with { State = BackupRunState.Failed, Error = error, FinishedAt = now })));

    public Task<BackupRefusal?> TryAddRunningAsync(BackupRun run, CancellationToken cancellationToken)
    {
        Require(run, BackupRunState.Running, needsOccurrence: run.Trigger == BackupTriggerKind.Scheduled);
        return Do<BackupRefusal?>(nameof(TryAddRunningAsync), cancellationToken, () =>
        {
            if (run.Trigger == BackupTriggerKind.Scheduled && HasOccurrence(run.ScheduledFor))
            {
                return BackupRefusal.OccurrenceTaken;
            }

            if (Any(BackupRunState.Running))
            {
                return BackupRefusal.Busy;
            }

            _rows.Add(run.Id, run);
            return null;
        });
    }

    public Task<bool> RecordDatabaseAsync(Guid id, string objectKey, long bytes, CancellationToken cancellationToken) =>
        Do(nameof(RecordDatabaseAsync), cancellationToken, () =>
            Change(id, BackupRunState.Running, r => r with { DatabaseObjectKey = objectKey, DatabaseBytes = bytes }));

    public Task<bool> SucceedAsync(Guid id, BackupOutcome outcome, DateTimeOffset now, CancellationToken cancellationToken) =>
        Do(nameof(SucceedAsync), cancellationToken, () => Change(id, BackupRunState.Running, r => r with
        {
            State = BackupRunState.Succeeded, FinishedAt = now, FilesCopied = outcome.FilesCopied, FilesBytes = outcome.FilesBytes,
            FilesMissing = outcome.FilesMissing,
        }));

    public Task<bool> FailAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        Do(nameof(FailAsync), cancellationToken, () =>
            Change(id, BackupRunState.Running, r => r with { State = BackupRunState.Failed, Error = error, FinishedAt = now }));

    public Task<IReadOnlyList<BackupRun>> ClaimPruneAsync(string destinationId, int keepCount, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keepCount, 1);
        return Do<IReadOnlyList<BackupRun>>(nameof(ClaimPruneAsync), cancellationToken, () =>
        {
            var candidates = NewestFirst(_rows.Values.Where(r =>
                r.DestinationId == destinationId
                && r.State is BackupRunState.Succeeded or BackupRunState.Failed
                && r.DatabaseObjectKey is not null
                && r.PrunedAt is null)).ToList();
            var lastComplete = candidates.Find(r => r.State == BackupRunState.Succeeded)?.Id;
            var claimed = candidates.Skip(keepCount).Where(r => r.Id != lastComplete).Select(r => r with { PrunedAt = now }).ToList();
            foreach (var row in claimed)
            {
                _rows[row.Id] = row;
            }

            return claimed;
        });
    }

    public Task<IReadOnlyList<BackupRun>> RecentAsync(int count, CancellationToken cancellationToken) =>
        Do<IReadOnlyList<BackupRun>>(nameof(RecentAsync), cancellationToken, () =>
            [.. NewestFirst(_rows.Values.Where(r => r.State != BackupRunState.Skipped)).Take(count)]);

    public Task<BackupRun?> LastSuccessAsync(CancellationToken cancellationToken) =>
        Do(nameof(LastSuccessAsync), cancellationToken, () =>
            NewestFirst(_rows.Values.Where(r => r.State == BackupRunState.Succeeded)).FirstOrDefault());

    public Task<DateTimeOffset?> LatestOccurrenceAsync(CancellationToken cancellationToken) =>
        Do(nameof(LatestOccurrenceAsync), cancellationToken, () => _rows.Values.Max(r => r.ScheduledFor));

    public Task RecordSkippedAsync(BackupRun skipped, CancellationToken cancellationToken)
    {
        Require(skipped, BackupRunState.Skipped, needsOccurrence: true);
        return Do(nameof(RecordSkippedAsync), cancellationToken, () => !HasOccurrence(skipped.ScheduledFor) && _rows.TryAdd(skipped.Id, skipped));
    }

    public Task<bool> TryAddQueuedAsync(BackupRun run, CancellationToken cancellationToken)
    {
        Require(run, BackupRunState.Queued);
        return Do(nameof(TryAddQueuedAsync), cancellationToken, () =>
            !Any(BackupRunState.Queued) && !Any(BackupRunState.Running) && _rows.TryAdd(run.Id, run));
    }

    public Task<BackupRun?> NextQueuedAsync(CancellationToken cancellationToken) =>
        Do(nameof(NextQueuedAsync), cancellationToken, () =>
            NewestFirst(_rows.Values.Where(r => r.State == BackupRunState.Queued)).LastOrDefault());

    public Task<bool> FailQueuedAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        Do(nameof(FailQueuedAsync), cancellationToken, () =>
            Change(id, BackupRunState.Queued, r => r with { State = BackupRunState.Failed, Error = error, FinishedAt = now }));

    public Task<bool> TryStartQueuedAsync(BackupRun running, CancellationToken cancellationToken)
    {
        Require(running, BackupRunState.Running);
        return Do(nameof(TryStartQueuedAsync), cancellationToken, () =>
            !Any(BackupRunState.Running) && Change(running.Id, BackupRunState.Queued, _ => running));
    }

    // A database would take such a row; for code under test it is always a mistake.
    private static void Require(BackupRun run, BackupRunState state, bool needsOccurrence = false)
    {
        if (run.State != state)
        {
            throw new ArgumentException($"The row must be {state}.", nameof(run));
        }

        if (needsOccurrence && run.ScheduledFor is null)
        {
            throw new ArgumentException("The row must have the occurrence it was scheduled for.", nameof(run));
        }
    }

    private static IOrderedEnumerable<BackupRun> NewestFirst(IEnumerable<BackupRun> rows) =>
        rows.OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id);

    private bool Any(BackupRunState state) => _rows.Values.Any(r => r.State == state);

    private bool HasOccurrence(DateTimeOffset? occurrence) => _rows.Values.Any(r => r.ScheduledFor == occurrence);

    // Changes the row only while it is in the state the caller expects.
    private bool Change(Guid id, BackupRunState from, Func<BackupRun, BackupRun> change)
    {
        if (!_rows.TryGetValue(id, out var row) || row.State != from)
        {
            return false;
        }

        _rows[id] = change(row);
        return true;
    }

    // One method is one atomic step, as a statement or transaction is in a database.
    private Task<T> Do<T>(string method, CancellationToken cancellationToken, Func<T> body)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return _failures.TryGetValue(method, out var failure) ? Task.FromException<T>(failure) : Task.FromResult(body());
        }
    }
}
