namespace ShipLean.Backups.Registration;

internal static class PostgresRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        // TODO: register what the Postgres copy needs whether or not the app uses it.
    }

    public static void Use(BackupsBuilder builder, Func<IServiceProvider, string> connectionString, PostgresCopyOptions? options)
    {
        // TODO: register the pg_dump IBackupDatabase.
    }
}
