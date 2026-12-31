using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ShipLean.Backups.Schedule;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Schedule;

[TestFixture]
public class ScheduleRegistrationTests
{
    [Test]
    public void UseInProcessRuns_WhenBuilt_ShouldRunTheScheduleAndTheWorker()
    {
        var services = new ServiceCollection();
        services.AddBackups(Options()).UseInProcessRuns<InMemoryBackupRunStore>();
        using var provider = Build(services);

        var hosted = provider.GetServices<IHostedService>().Select(service => service.GetType());

        hosted.ShouldBe([typeof(BackupWorker), typeof(BackupScheduleService)]);
        provider.GetRequiredService<IBackupTrigger>().ShouldBeSameAs(provider.GetRequiredService<InProcessBackupTrigger>());
    }

    [Test]
    public void UseQueuedRuns_WhenItRunsJobs_ShouldAlsoPollAndStillQueueRequests()
    {
        var services = new ServiceCollection();
        services.AddBackups(Options()).UseQueuedRuns<InMemoryBackupRunStore>(runsJobs: true);
        using var provider = Build(services);

        var hosted = provider.GetServices<IHostedService>().Select(service => service.GetType());

        // Stopped in reverse: the worker goes last.
        hosted.ShouldBe([typeof(BackupWorker), typeof(QueuedBackupPoller), typeof(BackupScheduleService)]);
        provider.GetRequiredService<IBackupTrigger>().ShouldBeOfType<QueuedBackupTrigger>();
    }

    [Test]
    public void Host_WhenTheScheduleIsRemovedByType_ShouldKeepTheWorker()
    {
        var services = new ServiceCollection();
        services.AddBackups(Options()).UseInProcessRuns<InMemoryBackupRunStore>();

        services.Remove(services.Single(service => service.ImplementationType == typeof(BackupScheduleService)));

        services.Where(service => service.ServiceType == typeof(IHostedService)).Select(service => service.ImplementationType)
            .ShouldBe([typeof(BackupWorker)]);
    }

    private static BackupsOptions Options() => new("my-app", "My App", "MYAPP_BACKUP_");

    // The other areas' parts are stood in for, so only what the schedule registers is under test.
    private static ServiceProvider Build(ServiceCollection services)
    {
        services.AddSingleton<IBackupConfigReader, SettableBackupConfigReader>();
        services.AddSingleton<IBackupRunCoordinator, UnusedCoordinator>();
        services.AddSingleton<IBackupLock, InMemoryBackupLock>();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        return (ServiceProvider)new DefaultServiceProviderFactory().CreateServiceProvider(services);
    }

    private sealed class UnusedCoordinator : IBackupRunCoordinator
    {
        public Task<BackupBeginResult> BeginAsync(BackupBeginRequest request, BackupConfig snapshot, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
