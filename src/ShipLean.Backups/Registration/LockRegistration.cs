using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Locking;

namespace ShipLean.Backups.Registration;

internal static class LockRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        // Nothing: each lock comes with the database it belongs to.
    }

    public static void UsePostgresLock(BackupsBuilder builder, Func<IServiceProvider, string> connectionString)
    {
        builder.Services.AddSingleton<IBackupLock>(provider => new PostgresBackupLock(
            () => connectionString(provider), provider.GetRequiredService<TimeProvider>()));
    }

    public static void UseInProcessLock(BackupsBuilder builder)
    {
        builder.Services.AddSingleton<IBackupLock, InProcessBackupLock>();
    }
}
