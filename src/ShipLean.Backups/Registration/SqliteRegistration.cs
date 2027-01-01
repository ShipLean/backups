using Microsoft.Extensions.DependencyInjection;

namespace ShipLean.Backups.Registration;

internal static class SqliteRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        // Nothing: all the copy needs comes with UseSqlite.
    }

    public static void Use(BackupsBuilder builder, Func<IServiceProvider, string> connectionString, SqliteCopyOptions? options)
    {
        builder.Services.AddSingleton<IBackupDatabase>(provider => new SqliteBackupDatabase(
            connectionString(provider), options ?? new SqliteCopyOptions(), provider.GetRequiredService<BackupTempFiles>(),
            provider.GetRequiredService<TimeProvider>()));
    }
}
