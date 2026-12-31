using Npgsql;

namespace ShipLean.Backups.Locking;

// One run at a time across every instance of an app: a session advisory lock held on a connection of its own, which is
// not pooled, so the lock can never sit in a pool after the lease is gone.
public sealed class PostgresBackupLock(Func<string> connectionString, TimeProvider clock) : IBackupLock
{
    // The server ends a lease session idle for 60 s (a live lease checks every 15 s), so a host that vanishes without
    // closing its socket frees the lock within a minute, not when TCP keepalive notices (about 2 h on Linux defaults).
    private const string SessionOptions = "-c idle_session_timeout=60000";

    public async Task<IBackupLease?> TryTakeAsync(CancellationToken cancellationToken)
    {
        var connection = NewConnection();
        PostgresBackupLease? lease = null;
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (await BackupAdvisoryLock.AskAsync(BackupAdvisoryLock.TrySql, connection, cancellationToken))
            {
                lease = new PostgresBackupLease(connection, clock);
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

    // The app's connection string, pinned to UTC, with pooling off and SessionOptions.
    private NpgsqlConnection NewConnection() => new(
        new NpgsqlConnectionStringBuilder(connectionString()) { Timezone = "UTC", Pooling = false, Options = SessionOptions }.ConnectionString);
}
