using Npgsql;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

public sealed class RacingRunStore(NpgsqlDataSource database, Rendezvous rendezvous) : PostgresRunStore(database)
{
    public override async Task<DateTimeOffset?> LatestOccurrenceAsync(CancellationToken cancellationToken) =>
        await rendezvous.PassAsync(await base.LatestOccurrenceAsync(cancellationToken));
}
