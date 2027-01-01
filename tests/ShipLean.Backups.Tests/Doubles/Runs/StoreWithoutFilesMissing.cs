using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Doubles.Runs;

// A store whose table has no column for FilesMissing: every row reads back with 0.
internal sealed class StoreWithoutFilesMissing : IBackupRunStore
{
    public InMemoryBackupRunStore Inner { get; } = new();

    public Task<IReadOnlyList<Guid>> RunningAsync(CancellationToken cancellationToken) => Inner.RunningAsync(cancellationToken);

    public Task<int> CloseAbandonedAsync(IReadOnlyList<Guid> ids, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        Inner.CloseAbandonedAsync(ids, error, now, cancellationToken);

    public Task<BackupRefusal?> TryAddRunningAsync(BackupRun run, CancellationToken cancellationToken) =>
        Inner.TryAddRunningAsync(run, cancellationToken);

    public Task<bool> RecordDatabaseAsync(Guid id, string objectKey, long bytes, CancellationToken cancellationToken) =>
        Inner.RecordDatabaseAsync(id, objectKey, bytes, cancellationToken);

    public Task<bool> SucceedAsync(Guid id, BackupOutcome outcome, DateTimeOffset now, CancellationToken cancellationToken) =>
        Inner.SucceedAsync(id, outcome, now, cancellationToken);

    public Task<bool> FailAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        Inner.FailAsync(id, error, now, cancellationToken);

    public async Task<IReadOnlyList<BackupRun>> ClaimPruneAsync(string destinationId, int keepCount, DateTimeOffset now, CancellationToken cancellationToken) =>
        Read(await Inner.ClaimPruneAsync(destinationId, keepCount, now, cancellationToken));

    public async Task<IReadOnlyList<BackupRun>> RecentAsync(int count, CancellationToken cancellationToken) =>
        Read(await Inner.RecentAsync(count, cancellationToken));

    public async Task<BackupRun?> LastSuccessAsync(CancellationToken cancellationToken) =>
        await Inner.LastSuccessAsync(cancellationToken) is { } row ? row with { FilesMissing = 0 } : null;

    public Task<DateTimeOffset?> LatestOccurrenceAsync(CancellationToken cancellationToken) => Inner.LatestOccurrenceAsync(cancellationToken);

    public Task RecordSkippedAsync(BackupRun skipped, CancellationToken cancellationToken) => Inner.RecordSkippedAsync(skipped, cancellationToken);

    private static IReadOnlyList<BackupRun> Read(IReadOnlyList<BackupRun> rows) => rows.Select(r => r with { FilesMissing = 0 }).ToList();
}
