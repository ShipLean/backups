using Microsoft.Extensions.DependencyInjection;

namespace ShipLean.Backups.Tests.Registration;

public class BackupsBuilderTests
{
    [Test]
    public void UseQueuedRuns_WhenAdded_ShouldShowOneStoreThroughBothInterfaces()
    {
        var services = new ServiceCollection();

        services.AddBackups(Options()).UseQueuedRuns<UnusedStore>(runsJobs: false);

        using var provider = (ServiceProvider)new DefaultServiceProviderFactory().CreateServiceProvider(services);
        var store = provider.GetRequiredService<IBackupRunStore>();
        store.ShouldBeSameAs(provider.GetRequiredService<IQueuedBackupRunStore>());
        store.ShouldBeOfType<UnusedStore>();
    }

    [Test]
    public void UseInProcessRuns_WhenTheStoreCannotQueue_ShouldRegisterOnlyTheRunStore()
    {
        var services = new ServiceCollection();

        services.AddBackups(Options()).UseInProcessRuns<UnusedRunStore>();

        services.ShouldContain(service => service.ServiceType == typeof(IBackupRunStore));
        services.ShouldNotContain(service => service.ServiceType == typeof(IQueuedBackupRunStore));
    }

    private static BackupsOptions Options() => new("my-app", "My App", "MYAPP_BACKUP_");

    // Registration never calls a store, so these only have to exist.
    private class UnusedRunStore : IBackupRunStore
    {
        public Task<IReadOnlyList<Guid>> RunningAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CloseAbandonedAsync(IReadOnlyList<Guid> ids, string error, DateTimeOffset now, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BackupRefusal?> TryAddRunningAsync(BackupRun run, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> RecordDatabaseAsync(Guid id, string objectKey, long bytes, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> SucceedAsync(Guid id, BackupOutcome outcome, DateTimeOffset now, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> FailAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<BackupRun>> ClaimPruneAsync(string destinationId, int keepCount, DateTimeOffset now, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<BackupRun>> RecentAsync(int count, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BackupRun?> LastSuccessAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<DateTimeOffset?> LatestOccurrenceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RecordSkippedAsync(BackupRun skipped, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class UnusedStore : UnusedRunStore, IQueuedBackupRunStore
    {
        public Task<bool> TryAddQueuedAsync(BackupRun run, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BackupRun?> NextQueuedAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> FailQueuedAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryStartQueuedAsync(BackupRun running, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
