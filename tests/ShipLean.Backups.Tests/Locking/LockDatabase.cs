using Npgsql;
using ShipLean.Backups.Tests.Support;

namespace ShipLean.Backups.Tests.Locking;

// A Postgres database of a test's own, and what the lock tests look at and do in it from outside. Its own connections
// are not pooled, so that every other session in the database belongs to the code under test.
internal sealed class LockDatabase
{
    private const string HolderSql =
        """
        SELECT pid FROM pg_locks
        WHERE locktype = 'advisory' AND classid = 1112233296 AND objid = 1 AND objsubid = 2 AND granted
          AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
        """;

    private const string SessionsSql =
        """
        SELECT count(*) FROM pg_stat_activity
        WHERE datname = current_database() AND pid <> pg_backend_pid() AND backend_type = 'client backend'
        """;

    private const string TerminateSql = "SELECT pg_terminate_backend(@pid, 10000)";

    private LockDatabase(string connectionString) => ConnectionString = connectionString;

    public string ConnectionString { get; }

    public static async Task<LockDatabase> CreateAsync() => new(await TestServers.NewDatabaseAsync());

    public async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    // Ends the session that holds the lock, as a restarted server or a dropped network would. The lock is free on return.
    public async Task TerminateHolderAsync()
    {
        await using var connection = await OpenAsync();
        await using var find = new NpgsqlCommand(HolderSql, connection);
        var pid = (int)(await find.ExecuteScalarAsync()).ShouldNotBeNull();
        await using var terminate = new NpgsqlCommand(TerminateSql, connection);
        terminate.Parameters.AddWithValue("pid", pid);
        ((bool)(await terminate.ExecuteScalarAsync())!).ShouldBeTrue();
    }

    // A closed session leaves the server a moment after the client has let go of it, so this asks until the count is the
    // expected one, or gives up and returns what it saw last.
    public async Task<long> SessionsAsync(long expected)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(SessionsSql, connection);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var count = (long)(await command.ExecuteScalarAsync())!;
        while (count != expected && !limit.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20));
            count = (long)(await command.ExecuteScalarAsync())!;
        }

        return count;
    }
}
