using System.Globalization;
using Npgsql;

namespace ShipLean.Backups.Locking;

// How long each part of holding the Postgres lock may take. The server ends a lease session it has not heard from for
// IdleLimit, and frees the lock, so a host that vanishes without closing its socket holds it for a minute and not until
// TCP keepalive notices (about 2 h on Linux defaults). A holder cut off by a network that goes silent must be told
// before that, or a second run starts while the first still counts as going. So LongestSilence must stay under
// IdleLimit: the wait for the next check, the check's CommandTimeout, then Npgsql's cancel request, which is a new
// connection tried twice (with SSL and without) for ConnectTimeout each, and CancellationWait for the answer:
// 15 + 10 + 2 x 10 + 2 = 47 s of 60.
internal sealed record BackupLeaseTimes(
    TimeSpan CheckInterval, TimeSpan CommandTimeout, TimeSpan ConnectTimeout, TimeSpan CancellationWait, TimeSpan IdleLimit)
{
    public static readonly BackupLeaseTimes Default = new(
        CheckInterval: TimeSpan.FromSeconds(15),
        CommandTimeout: TimeSpan.FromSeconds(10),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        CancellationWait: TimeSpan.FromSeconds(2),
        IdleLimit: TimeSpan.FromSeconds(60));

    public TimeSpan LongestSilence => CheckInterval + CommandTimeout + (2 * ConnectTimeout) + CancellationWait;

    // The app's connection string, with all that the lock depends on set whatever the app chose: pinned to UTC, not
    // pooled (nor multiplexed, which needs pooling), ended by the server when idle, and bounded as above. Npgsql's own
    // keepalive is off, so that the only commands on the session are the lock's.
    public string ConnectionString(string appConnectionString) => new NpgsqlConnectionStringBuilder(appConnectionString)
    {
        Timezone = "UTC",
        Pooling = false,
        Multiplexing = false,
        Options = string.Create(CultureInfo.InvariantCulture, $"-c idle_session_timeout={(long)IdleLimit.TotalMilliseconds}"),
        CommandTimeout = (int)CommandTimeout.TotalSeconds,
        Timeout = (int)ConnectTimeout.TotalSeconds,
        CancellationTimeout = (int)CancellationWait.TotalMilliseconds,
        KeepAlive = 0,
    }.ConnectionString;
}
