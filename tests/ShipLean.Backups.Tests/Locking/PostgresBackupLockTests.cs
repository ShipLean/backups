using Microsoft.Extensions.Time.Testing;
using Npgsql;
using ShipLean.Backups.Locking;

namespace ShipLean.Backups.Tests.Locking;

public class PostgresBackupLockTests
{
    // The statements and numbers ShipLean runs today, written out here so that a change to the package's own shows.
    private const string ShipLeanTrySql = "SELECT pg_try_advisory_lock(@namespace, @key)";
    private const string ShipLeanUnlockSql = "SELECT pg_advisory_unlock(@namespace, @key)";
    private const int ShipLeanNamespace = 0x42_4B_55_50;
    private const int ShipLeanKey = 1;

    private static readonly TimeSpan CheckInterval = BackupLeaseTimes.Default.CheckInterval;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
    private LockDatabase _database = null!;

    [SetUp]
    public async Task CreateDatabase() => _database = await LockDatabase.CreateAsync();

    [Test]
    public async Task PostgresLock_WhenTakenWithShipLeansSql_ShouldBeSeenAsHeld()
    {
        var backupLock = Lock();
        await using var shipLean = await _database.OpenAsync();
        (await RunShipLeanAsync(shipLean, ShipLeanTrySql)).ShouldBeTrue();

        (await backupLock.TryTakeAsync(default)).ShouldBeNull();
        (await backupLock.IsHeldAsync(default)).ShouldBeTrue();
        (await RunShipLeanAsync(shipLean, ShipLeanUnlockSql)).ShouldBeTrue();

        await using var lease = (await backupLock.TryTakeAsync(default)).ShouldNotBeNull();
        (await RunShipLeanAsync(shipLean, ShipLeanTrySql)).ShouldBeFalse();
    }

    [Test]
    public async Task IsHeld_WhenTheLockIsHeldInAnotherDatabase_ShouldBeFalse()
    {
        var elsewhere = await LockDatabase.CreateAsync();
        var elsewhereString = elsewhere.ConnectionString;
        await using var lease = (await new PostgresBackupLock(() => elsewhereString, _clock).TryTakeAsync(default)).ShouldNotBeNull();

        var held = await Lock().IsHeldAsync(default);

        held.ShouldBeFalse();
    }

    [Test]
    public async Task Lease_WhenConnectionTerminated_ShouldSignalLost()
    {
        await using var lease = (await Lock().TryTakeAsync(default)).ShouldNotBeNull();
        _clock.Advance(CheckInterval);
        await lease.EnsureHeldAsync(default);
        lease.Lost.IsCancellationRequested.ShouldBeFalse();

        await _database.TerminateHolderAsync();

        // Only the clock moves: nothing but the lease's own check may notice.
        await AdvanceUntilLostAsync(lease);
        lease.Lost.IsCancellationRequested.ShouldBeTrue();
    }

    // One interval and no more: a lease that waits longer than the server's idle limit is ended before its first check.
    [Test]
    public async Task Lease_WhenOneIntervalHasPassed_ShouldHaveChecked()
    {
        await using var lease = (await Lock().TryTakeAsync(default)).ShouldNotBeNull();
        await _database.TerminateHolderAsync();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lease.Lost.Register(() => lost.TrySetResult());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var onLimit = limit.Token.Register(() => lost.TrySetCanceled());

        _clock.Advance(CheckInterval);

        // Throws when the time is up and nothing has noticed.
        await lost.Task;
        lease.Lost.IsCancellationRequested.ShouldBeTrue();
    }

    [Test]
    public async Task EnsureHeld_WhenLost_ShouldThrow()
    {
        await using var lease = (await Lock().TryTakeAsync(default)).ShouldNotBeNull();
        await _database.TerminateHolderAsync();

        await Should.ThrowAsync<BackupLeaseLostException>(() => lease.EnsureHeldAsync(default));

        lease.Lost.IsCancellationRequested.ShouldBeTrue();
        await Should.ThrowAsync<BackupLeaseLostException>(() => lease.EnsureHeldAsync(default));
    }

    [Test]
    public async Task EnsureHeld_WhenCalledAtOnce_ShouldTakeTurnsOnTheConnection()
    {
        await using var lease = (await Lock().TryTakeAsync(default)).ShouldNotBeNull();

        var checks = Enumerable.Range(0, 50).Select(_ => Task.Run(() => lease.EnsureHeldAsync(default))).ToList();
        _clock.Advance(CheckInterval);

        await Should.NotThrowAsync(() => Task.WhenAll(checks));
        lease.Lost.IsCancellationRequested.ShouldBeFalse();
    }

    [Test]
    public async Task Dispose_WhenLeaseReleased_ShouldFreeLockAndEndItsSession()
    {
        var backupLock = Lock();
        var lease = (await backupLock.TryTakeAsync(default)).ShouldNotBeNull();
        (await _database.SessionsAsync(1)).ShouldBe(1);

        await lease.DisposeAsync();

        (await backupLock.IsHeldAsync(default)).ShouldBeFalse();
        (await _database.SessionsAsync(0)).ShouldBe(0);
        await lease.DisposeAsync();
        lease.Lost.IsCancellationRequested.ShouldBeFalse();
        await Should.ThrowAsync<ObjectDisposedException>(() => lease.EnsureHeldAsync(default));
    }

    [Test]
    public async Task TryTake_WhenItGivesNoLease_ShouldLeaveNoSession()
    {
        var backupLock = Lock();
        await using var lease = (await backupLock.TryTakeAsync(default)).ShouldNotBeNull();

        (await backupLock.TryTakeAsync(default)).ShouldBeNull();
        (await backupLock.IsHeldAsync(default)).ShouldBeTrue();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => backupLock.TryTakeAsync(cancelled.Token));

        (await _database.SessionsAsync(1)).ShouldBe(1);
    }

    // What the server saw of each session as it logged in: nothing else shows the settings of another session.
    [Test]
    public async Task TryTake_WhenItOpensItsSession_ShouldSetUtcAndTheIdleLimit()
    {
        const string SETUP =
            """
            CREATE TABLE login (idle text, zone text);
            CREATE FUNCTION record_login() RETURNS event_trigger LANGUAGE plpgsql AS
                $$ BEGIN INSERT INTO login VALUES (current_setting('idle_session_timeout'), current_setting('TimeZone')); END $$;
            CREATE EVENT TRIGGER record_login ON login EXECUTE FUNCTION record_login();
            """;
        const string READ = "SELECT idle || ' ' || zone FROM login";
        await using var observer = await _database.OpenAsync();
        await using (var setup = new NpgsqlCommand(SETUP, observer))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var connectionString = new NpgsqlConnectionStringBuilder(_database.ConnectionString) { Timezone = "Asia/Bangkok" }.ConnectionString;

        await using var lease = await new PostgresBackupLock(() => connectionString, _clock).TryTakeAsync(default);

        await using var read = new NpgsqlCommand(READ, observer);
        (await read.ExecuteScalarAsync()).ShouldBe("1min UTC");
    }

    // The connection stays open and the lock stays taken, but the lease can no longer tell. A view of the test's own
    // stands in front of pg_locks, and then stops working.
    [Test]
    public async Task Lease_WhenTheCheckItselfFails_ShouldSignalLostAndStillFreeTheLock()
    {
        const string BEFORE =
            """
            CREATE SCHEMA front;
            CREATE VIEW front.pg_locks AS SELECT * FROM pg_catalog.pg_locks;
            DO $$ BEGIN EXECUTE format('ALTER DATABASE %I SET search_path = front, pg_catalog', current_database()); END $$;
            """;
        const string BREAK = "CREATE OR REPLACE VIEW front.pg_locks AS SELECT * FROM pg_catalog.pg_locks WHERE 1 / (pid - pid) = 1";
        const string REPAIR = "DROP VIEW front.pg_locks";
        await using var observer = await _database.OpenAsync();
        await ExecuteAsync(observer, BEFORE);
        var backupLock = Lock();
        var lease = (await backupLock.TryTakeAsync(default)).ShouldNotBeNull();
        await lease.EnsureHeldAsync(default);
        await ExecuteAsync(observer, BREAK);
        await Should.ThrowAsync<PostgresException>(() => lease.EnsureHeldAsync(default));

        await AdvanceUntilLostAsync(lease);

        await Should.ThrowAsync<BackupLeaseLostException>(() => lease.EnsureHeldAsync(default));
        await ExecuteAsync(observer, REPAIR);
        (await backupLock.IsHeldAsync(default)).ShouldBeTrue();
        await lease.DisposeAsync();
        (await backupLock.IsHeldAsync(default)).ShouldBeFalse();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> RunShipLeanAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("namespace", ShipLeanNamespace);
        command.Parameters.AddWithValue("key", ShipLeanKey);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private PostgresBackupLock Lock()
    {
        var connectionString = _database.ConnectionString;
        return new PostgresBackupLock(() => connectionString, _clock);
    }

    // The next check is only waited for once the one before has finished, so one advance may come too early for it.
    private async Task AdvanceUntilLostAsync(IBackupLease lease)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lease.Lost.Register(() => lost.TrySetResult());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!lost.Task.IsCompleted)
        {
            limit.Token.ThrowIfCancellationRequested();
            _clock.Advance(CheckInterval);
            await Task.WhenAny(lost.Task, Task.Delay(TimeSpan.FromMilliseconds(100), limit.Token));
        }
    }
}
