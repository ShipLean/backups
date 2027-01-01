using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ShipLean.Backups.Job;

namespace ShipLean.Backups.Registration;

internal static class JobRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        builder.Services.TryAddSingleton<BackupJobMetrics>();
        builder.Services.TryAddSingleton<BackupRunWriter>();
        builder.Services.TryAddSingleton<BackupRetention>();
        builder.Services.TryAddSingleton<IBackupJob, BackupJob>();
    }
}
