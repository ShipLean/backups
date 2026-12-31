using System.Collections.Concurrent;

namespace ShipLean.Backups.Testing.Runs;

// Keeps every finished run it is told about, oldest first.
public sealed class RecordingBackupObserver : IBackupObserver
{
    private readonly ConcurrentQueue<BackupRunFinished> _finished = new();

    public IReadOnlyList<BackupRunFinished> Finished => [.. _finished];

    public void RunFinished(BackupRunFinished finished) => _finished.Enqueue(finished);
}
