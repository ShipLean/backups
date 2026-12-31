namespace ShipLean.Backups.Tests.Schedule;

// IBackupConfigReader over a config the test sets (null: nothing saved), counting reads. Failure makes a read throw.
public sealed class CountingConfigReader(BackupConfig? config) : IBackupConfigReader
{
    private int _reads;

    public BackupConfig? Config { get; set; } = config;

    public Exception? Failure { get; set; }

    public int Reads => Volatile.Read(ref _reads);

    public Task<BackupConfig?> ReadAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        return Failure is { } failure ? Task.FromException<BackupConfig?>(failure) : Task.FromResult(Config);
    }
}
