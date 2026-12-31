namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

public sealed class NotesObserver(FinishedRuns runs) : IBackupObserver
{
    public void RunFinished(BackupRunFinished finished) => runs.Add(finished);
}
