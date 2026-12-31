using Npgsql;

namespace ShipLean.Backups.Locking;

// One run at a time across every instance of an app: a session advisory lock held on a connection of its own, which is
// not pooled, so the lock can never sit in a pool after the lease is gone.
public sealed class PostgresBackupLock : IBackupLock
{
    private readonly Func<string> _connectionString;
    private readonly TimeProvider _clock;
    private readonly BackupLeaseTimes _times;

    public PostgresBackupLock(Func<string> connectionString, TimeProvider clock)
        : this(connectionString, clock, BackupLeaseTimes.Default)
    {
    }

    internal PostgresBackupLock(Func<string> connectionString, TimeProvider clock, BackupLeaseTimes times)
    {
        _connectionString = connectionString;
        _clock = clock;
        _times = times;
    }

    public async Task<IBackupLease?> TryTakeAsync(CancellationToken cancellationToken)
    {
        var connection = NewConnection();
        PostgresBackupLease? lease = null;
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (await BackupAdvisoryLock.AskAsync(BackupAdvisoryLock.TrySql, connection, cancellationToken))
            {
                lease = new PostgresBackupLease(connection, _clock, _times.CheckInterval);
            }

            return lease;
        }
        finally
        {
            if (lease is null)
            {
                // Unpooled: closing ends the session and releases the lock if it was taken.
                await connection.DisposeAsync();
            }
        }
    }

    public async Task<bool> IsHeldAsync(CancellationToken cancellationToken)
    {
        await using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        return await BackupAdvisoryLock.AskAsync(BackupAdvisoryLock.HeldSql, connection, cancellationToken);
    }

    private NpgsqlConnection NewConnection() => new(_times.ConnectionString(_connectionString()));
}
