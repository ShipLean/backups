using Npgsql;

namespace ShipLean.Backups.Locking;

// The Postgres lock is pg_try_advisory_lock(NAMESPACE, KEY), the two-int form, kept apart from the one-bigint form and
// from other namespaces. Advisory locks are per database. The numbers never change: old and new versions of an app run
// side by side while it is being deployed.
internal static class BackupAdvisoryLock
{
    public const int NAMESPACE = 0x42_4B_55_50;
    public const int KEY = 1;

    public const string TrySql = "SELECT pg_try_advisory_lock(@namespace, @key)";
    public const string UnlockSql = "SELECT pg_advisory_unlock(@namespace, @key)";

    // True while this session holds the lock.
    public const string HeldByThisSessionSql =
        """
        SELECT EXISTS (
            SELECT 1 FROM pg_locks
            WHERE locktype = 'advisory' AND classid = @namespace AND objid = @key AND objsubid = 2 AND pid = pg_backend_pid() AND granted)
        """;

    // True while some session in this database holds it.
    public const string HeldSql =
        """
        SELECT EXISTS (
            SELECT 1 FROM pg_locks l JOIN pg_database d ON d.oid = l.database
            WHERE l.locktype = 'advisory' AND l.classid = @namespace AND l.objid = @key AND l.objsubid = 2 AND l.granted
              AND d.datname = current_database())
        """;

    public static NpgsqlCommand Command(string sql, NpgsqlConnection connection)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("namespace", NAMESPACE);
        command.Parameters.AddWithValue("key", KEY);
        return command;
    }

    public static async Task<bool> AskAsync(string sql, NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = Command(sql, connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
