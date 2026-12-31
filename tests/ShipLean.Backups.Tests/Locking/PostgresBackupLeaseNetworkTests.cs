using Npgsql;
using ShipLean.Backups.Locking;

namespace ShipLean.Backups.Tests.Locking;

// The Postgres lock with something other than a plain network between it and the server, and the times that rest on it.
public class PostgresBackupLeaseNetworkTests
{
    // Settings an app may have that would each keep a cut-off holder waiting for longer than the server does.
    private const int AppConnectTimeout = 600;

    private LockDatabase _database = null!;

    [SetUp]
    public async Task CreateDatabase() => _database = await LockDatabase.CreateAsync();

    // Real time, with every limit shortened: the server's own clock ends the session.
    [Test]
    public async Task Lease_WhenTheNetworkGoesSilent_ShouldSignalLostBeforeTheServerFreesTheLock()
    {
        var times = new BackupLeaseTimes(
            CheckInterval: TimeSpan.FromSeconds(1),
            CheckLimit: TimeSpan.FromSeconds(4),
            CommandTimeout: TimeSpan.FromSeconds(1),
            ConnectTimeout: TimeSpan.FromSeconds(1),
            CancellationWait: TimeSpan.FromMilliseconds(500),
            IdleLimit: TimeSpan.FromSeconds(9));
        var proxy = TcpProxy.To(_database.ConnectionString);
        var appString = AppString(proxy.Through(_database.ConnectionString));
        var lease = (await new PostgresBackupLock(() => appString, TimeProvider.System, times).TryTakeAsync(default)).ShouldNotBeNull();
        try
        {
            proxy.GoSilent();

            var next = await TakeWhenFreeAsync();

            var toldBeforeTheLockWasFree = lease.Lost.IsCancellationRequested;
            await next.DisposeAsync();
            toldBeforeTheLockWasFree.ShouldBeTrue();
        }
        finally
        {
            // First, so that nothing is left waiting for an answer.
            proxy.Dispose();
            await lease.DisposeAsync();
        }
    }

    // As when the host name can't be looked up either: Npgsql then waits for far longer than its own limits say.
    [Test]
    public async Task Lease_WhenACheckHangs_ShouldSignalLostAtTheChecksOwnLimit()
    {
        var times = BackupLeaseTimes.Default with
        {
            CheckInterval = TimeSpan.FromSeconds(1),
            CheckLimit = TimeSpan.FromSeconds(1),
            CommandTimeout = TimeSpan.FromMinutes(10),
        };
        var proxy = TcpProxy.To(_database.ConnectionString);
        var throughProxy = proxy.Through(_database.ConnectionString);
        var lease = (await new PostgresBackupLock(() => throughProxy, TimeProvider.System, times).TryTakeAsync(default)).ShouldNotBeNull();
        try
        {
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = lease.Lost.Register(() => lost.TrySetResult());
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var onLimit = limit.Token.Register(() => lost.TrySetCanceled());

            proxy.GoSilent();

            // Throws when the time is up and nothing has noticed.
            await lost.Task;
            await Should.ThrowAsync<BackupLeaseLostException>(() => lease.EnsureHeldAsync(default));
        }
        finally
        {
            proxy.Dispose();
            await lease.DisposeAsync();
        }
    }

    // The server never learns that the session was closed, so only an unlock can free the lock.
    [Test]
    public async Task Dispose_WhenTheServerIsSlowToSeeTheClose_ShouldHaveFreedTheLockAlready()
    {
        using var proxy = TcpProxy.To(_database.ConnectionString);
        var throughProxy = proxy.Through(_database.ConnectionString);
        var lease = (await new PostgresBackupLock(() => throughProxy, TimeProvider.System).TryTakeAsync(default)).ShouldNotBeNull();
        proxy.HoldCloses();

        await lease.DisposeAsync();

        await using var next = await Direct().TryTakeAsync(default);
        next.ShouldNotBeNull();
    }

    [Test]
    public async Task TryTake_WhenTheAppAsksForMultiplexing_ShouldTakeTheLock()
    {
        var appString = new NpgsqlConnectionStringBuilder(_database.ConnectionString) { Multiplexing = true }.ConnectionString;
        var backupLock = new PostgresBackupLock(() => appString, TimeProvider.System);

        await using var lease = await backupLock.TryTakeAsync(default);

        lease.ShouldNotBeNull();
        (await backupLock.IsHeldAsync(default)).ShouldBeTrue();
    }

    [Test]
    public void DefaultTimes_WhenTheNetworkGoesSilent_ShouldNoticeWithinTheIdleLimit()
    {
        var times = BackupLeaseTimes.Default;

        times.LongestSilence.ShouldBe(times.CheckInterval + times.CheckLimit);
        times.LongestSilence.ShouldBeLessThan(times.IdleLimit);
    }

    [Test]
    public void ConnectionString_WhenTheAppSetsItsOwnTimes_ShouldPinTheLocks()
    {
        var appString = new NpgsqlConnectionStringBuilder(AppString("Host=db")) { KeepAlive = 5, Pooling = true, Multiplexing = true }.ConnectionString;

        var pinned = new NpgsqlConnectionStringBuilder(BackupLeaseTimes.Default.ConnectionString(appString));

        (pinned.CommandTimeout, pinned.Timeout, pinned.CancellationTimeout, pinned.KeepAlive).ShouldBe((10, 10, 2000, 0));
        (pinned.Pooling, pinned.Multiplexing, pinned.Options).ShouldBe((false, false, "-c idle_session_timeout=60000"));
    }

    private static string AppString(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString)
    {
        CommandTimeout = 0,
        Timeout = AppConnectTimeout,
        CancellationTimeout = 0,
    }.ConnectionString;

    private PostgresBackupLock Direct()
    {
        var connectionString = _database.ConnectionString;
        return new PostgresBackupLock(() => connectionString, TimeProvider.System);
    }

    // What another instance does: it tries until the server has let go.
    private async Task<IBackupLease> TakeWhenFreeAsync()
    {
        var other = Direct();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var lease = await other.TryTakeAsync(limit.Token);
        while (lease is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), limit.Token);
            lease = await other.TryTakeAsync(limit.Token);
        }

        return lease;
    }
}
