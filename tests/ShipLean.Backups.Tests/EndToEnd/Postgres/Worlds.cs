using Microsoft.Extensions.Time.Testing;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// Waiting for what hosts on a clock of the test's do.
public static class Worlds
{
    // Moves the clock on until done says so, giving the hosts real time between the steps.
    public static async Task AdvanceUntilAsync(FakeTimeProvider clock, TimeSpan step, Func<Task<bool>> done)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var again = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (!await done())
        {
            clock.Advance(step);
            await again.WaitForNextTickAsync(limit.Token);
        }
    }

    public static async Task WaitUntilAsync(Func<Task<bool>> done)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var again = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (!await done())
        {
            await again.WaitForNextTickAsync(limit.Token);
        }
    }

    // Ends the session that holds the backup lock, from outside, as a dead process or a cut network does.
    public static async Task KillLockHolderAsync(ConsumerDatabase app)
    {
        await using var command = app.Data.CreateCommand(
            "SELECT count(*) FROM (SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype = 'advisory' AND classid = 1112233296 AND objid = 1 "
            + "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())) AS killed");
        ((long)(await command.ExecuteScalarAsync())!).ShouldBe(1);
        await WaitUntilAsync(async () => await LockHoldersAsync(app) == 0);
    }

    public static async Task<long> LockHoldersAsync(ConsumerDatabase app)
    {
        await using var command = app.Data.CreateCommand(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
