using System.Collections.Concurrent;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

public sealed class FinishedRuns
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<BackupRunFinished>> _runs = new();

    public void Add(BackupRunFinished finished) => Of(finished.RunId).TrySetResult(finished);

    public async Task<BackupRunFinished> WaitAsync(Guid runId, CancellationToken cancellationToken)
    {
        var run = Of(runId);
        await using var limit = cancellationToken.Register(() => run.TrySetCanceled(cancellationToken));
        return await run.Task;
    }

    private TaskCompletionSource<BackupRunFinished> Of(Guid runId) =>
        _runs.GetOrAdd(runId, _ => new TaskCompletionSource<BackupRunFinished>(TaskCreationOptions.RunContinuationsAsynchronously));
}
