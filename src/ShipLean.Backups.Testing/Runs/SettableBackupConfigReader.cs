namespace ShipLean.Backups.Testing.Runs;

// Settings a test sets. Null, as at the start, means nothing was ever saved.
public sealed class SettableBackupConfigReader : IBackupConfigReader
{
    public BackupConfig? Config { get; set; }

    public Task<BackupConfig?> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Config);
    }
}
