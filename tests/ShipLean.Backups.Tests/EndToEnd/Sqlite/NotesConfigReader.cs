namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

public sealed class NotesConfigReader(NotesSettings settings) : IBackupConfigReader
{
    public Task<BackupConfig?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult<BackupConfig?>(settings.Saved);
}
