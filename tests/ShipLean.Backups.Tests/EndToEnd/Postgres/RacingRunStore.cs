using Npgsql;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

public sealed class RacingRunStore(NpgsqlDataSource database, Rendezvous rendezvous) : PostgresRunStore(database)
{
    private int _reads;

    // How often this host's schedule has read its cursor.
    public int Reads => Volatile.Read(ref _reads);

    public override async Task<DateTimeOffset?> LatestOccurrenceAsync(CancellationToken cancellationToken)
    {
        var read = await base.LatestOccurrenceAsync(cancellationToken);
        Interlocked.Increment(ref _reads);
        return await rendezvous.PassAsync(read, this);
    }
}
