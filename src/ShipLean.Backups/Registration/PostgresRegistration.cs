using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Database.Postgres;

namespace ShipLean.Backups.Registration;

internal static class PostgresRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        // Nothing to register until the app calls UsePostgres.
    }

    public static void Use(BackupsBuilder builder, Func<IServiceProvider, string> connectionString, PostgresCopyOptions? options)
    {
        // Parsed here too, so that a wrong name stops the app at start and not the first backup. The list is copied, so
        // that what was checked is what gets used.
        var copied = new PostgresCopyOptions { ExcludeRowsOf = [.. options?.ExcludeRowsOf ?? []] };
        _ = ExcludedTable.ParseAll(copied);
        builder.Services.AddSingleton<IBackupDatabase>(provider => new PostgresBackupDatabase(
            builder.Options, provider.GetRequiredService<IConfiguration>(), () => connectionString(provider), copied));
    }
}
