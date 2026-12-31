namespace ShipLean.Backups.Registration;

internal static class SqliteRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        // TODO: register what the SQLite copy needs whether or not the app uses it.
    }

    public static void Use(BackupsBuilder builder, Func<IServiceProvider, string> connectionString, SqliteCopyOptions? options)
    {
        // TODO: register the SQLite IBackupDatabase.
    }
}
