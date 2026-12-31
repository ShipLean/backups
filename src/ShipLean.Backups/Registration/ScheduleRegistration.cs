using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Runs;
using ShipLean.Backups.Schedule;

namespace ShipLean.Backups.Registration;

internal static class ScheduleRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        // Nothing is shared: a web process that only queues must not get a worker or a schedule.
    }

    public static void UseInProcessRuns(BackupsBuilder builder)
    {
        AddRunner(builder.Services);
        builder.Services.AddSingleton<IBackupTrigger>(provider => provider.GetRequiredService<InProcessBackupTrigger>());
        builder.Services.AddHostedService<BackupScheduleService>();
    }

    public static void UseQueuedRuns(BackupsBuilder builder, bool runsJobs)
    {
        builder.Services.AddSingleton<IBackupTrigger, QueuedBackupTrigger>();
        if (!runsJobs)
        {
            return;
        }
        AddRunner(builder.Services);
        builder.Services.AddHostedService<QueuedBackupPoller>();
        builder.Services.AddHostedService<BackupScheduleService>();
    }

    // Hosted services stop in the reverse of the order they are added, so the worker, added first, stops after whatever
    // hands it runs.
    private static void AddRunner(IServiceCollection services)
    {
        services.AddSingleton<BackupQueue>();
        services.AddSingleton<InProcessBackupTrigger>();
        services.AddSingleton<AbandonedRuns>();
        services.AddHostedService<BackupWorker>();
    }
}
