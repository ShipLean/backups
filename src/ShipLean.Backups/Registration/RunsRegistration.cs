using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Runs;

namespace ShipLean.Backups.Registration;

internal static class RunsRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        builder.Services.AddSingleton<IBackupRunCoordinator, BackupRunCoordinator>();
    }
}
