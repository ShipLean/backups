namespace ShipLean.Backups.Registration;

internal static class LockRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        // TODO: register what both locks need.
    }

    public static void UsePostgresLock(BackupsBuilder builder, Func<IServiceProvider, string> connectionString)
    {
        // TODO: register the Postgres advisory lock as IBackupLock.
    }

    public static void UseInProcessLock(BackupsBuilder builder)
    {
        // TODO: register the in-process IBackupLock.
    }
}
