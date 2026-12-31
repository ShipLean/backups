using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ShipLean.Backups.Schedule;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Schedule;

// The separate worker: a web process queues, QueuedBackupPoller elsewhere starts the run. A poller's sleep starts before
// its look, so seeing the next one means the look before it has finished.
[TestFixture]
public class QueuedBackupTests : BackupScheduleFixture
{
    private const string Admin = "admin";

    [Test]
    public async Task QueuedRequest_WhenWebOnly_ShouldAddARowAndRunNothing()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Time);
        services.AddBackups(new BackupsOptions("my-app", "My App", "MYAPP_BACKUP_")).UseQueuedRuns<InMemoryBackupRunStore>(runsJobs: false);
        services.AddSingleton<IBackupConfigReader>(Configs);
        using var provider = (ServiceProvider)new DefaultServiceProviderFactory().CreateServiceProvider(services);
        var trigger = provider.GetRequiredService<IBackupTrigger>();

        var result = await trigger.RequestAsync(BackupTriggerKind.Manual, Admin, null, CancellationToken.None);

        var row = provider.GetRequiredService<InMemoryBackupRunStore>().Rows.ShouldHaveSingleItem();
        row.ShouldBe(result.Run);
        row.State.ShouldBe(BackupRunState.Queued);
        row.Trigger.ShouldBe(BackupTriggerKind.Manual);
        row.RequestedBy.ShouldBe(Admin);
        row.StartedAt.ShouldBe(Start);
        services.ShouldNotContain(service => service.ServiceType == typeof(IHostedService));
        services.ShouldNotContain(service => service.ServiceType == typeof(BackupQueue));
        services.ShouldNotContain(service => service.ServiceType == typeof(ShipLean.Backups.Runs.AbandonedRuns));
    }

    [Test]
    public async Task QueuedRequest_WhenOneIsWaitingOrRunning_ShouldRefuseBusy()
    {
        var web = NewInstance().Web;
        (await RequestAsync(web)).Run.ShouldNotBeNull();

        var whileQueued = await RequestAsync(web);
        await Store.FailQueuedAsync(Rows().Single().Id, "cleared", Start, CancellationToken.None);
        await Store.TryAddRunningAsync(BackupRuns.Running(Start), CancellationToken.None);
        var whileRunning = await RequestAsync(web);

        whileQueued.Refusal.ShouldBe(BackupRefusal.Busy);
        whileRunning.Refusal.ShouldBe(BackupRefusal.Busy);
        whileRunning.Run.ShouldBeNull();
    }

    [Test]
    public async Task QueuedRequest_WhenNotConfigured_ShouldRefuseAndAddNoRow()
    {
        Configs.Config = null;

        var refused = await RequestAsync(NewInstance().Web);

        refused.Refusal.ShouldBe(BackupRefusal.NotConfigured);
        Rows().ShouldBeEmpty();
    }

    [Test]
    public async Task QueuedRequest_WhenWorkerPolls_ShouldRunOnce()
    {
        var queued = (await RequestAsync(NewInstance().Web)).Run!;
        Probe.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Both pollers have read the queued row before either of them begins it.
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        Coordinator.BeforeBegin = () =>
        {
            if (Interlocked.Increment(ref arrived) == 2)
            {
                both.SetResult();
            }
            return both.Task;
        };
        var first = await PollingAsync();
        var second = await PollingAsync();

        var (run, _) = await Probe.NextStartAsync();
        await NextLookAsync(first, second);
        Probe.Gate.SetResult();
        await Probe.NextEndAsync();
        await NextLookAsync(first, second);

        Coordinator.Calls.ShouldBe(2);
        run.Id.ShouldBe(queued.Id);
        Probe.StartCount.ShouldBe(1);
        var row = Rows().ShouldHaveSingleItem();
        row.State.ShouldBe(BackupRunState.Succeeded);
        row.RequestedBy.ShouldBe(Admin);
    }

    [Test]
    public async Task QueuedRequest_WhenLockBusy_ShouldWaitAndThenRun()
    {
        var queued = (await RequestAsync(NewInstance().Web)).Run!;
        var held = (await Lock.TryTakeAsync(CancellationToken.None)).ShouldNotBeNull();
        var worker = await PollingAsync();
        (await worker.Clock.NextSleepAsync()).ShouldBe(QueuedBackupPoller.PollInterval);
        await NextLookAsync(worker);
        await NextLookAsync(worker);
        Rows().ShouldHaveSingleItem().State.ShouldBe(BackupRunState.Queued);
        Probe.StartCount.ShouldBe(0);

        await held.DisposeAsync();
        Time.Advance(QueuedBackupPoller.PollInterval);

        var (run, _) = await Probe.NextStartAsync();
        run.Id.ShouldBe(queued.Id);
        await Probe.NextEndAsync();
        Rows().ShouldHaveSingleItem().State.ShouldBe(BackupRunState.Succeeded);
    }

    [Test]
    public async Task QueuedRequest_WhenSettingsChangeAfterTheClick_ShouldRunWithTheNewOnes()
    {
        await RequestAsync(NewInstance().Web);
        var changed = Config(bucket: "another-bucket", generation: 2, updatedAt: Start.AddMinutes(1));
        Configs.Config = changed;

        await PollingAsync();

        var (_, snapshot) = await Probe.NextStartAsync();
        snapshot.ShouldBeSameAs(changed);
        await Probe.NextEndAsync();
        Rows().ShouldHaveSingleItem().PassphraseGeneration.ShouldBe(2);
    }

    [Test]
    public async Task QueuedRequest_WhenSettingsAreGone_ShouldFailTheRow()
    {
        await RequestAsync(NewInstance().Web);
        Configs.Config = null;

        var worker = await PollingAsync();
        await worker.Clock.NextSleepAsync();
        await NextLookAsync(worker);

        var row = Rows().ShouldHaveSingleItem();
        row.State.ShouldBe(BackupRunState.Failed);
        row.Error.ShouldBe(QueuedBackupPoller.NotConfiguredError);
        Probe.StartCount.ShouldBe(0);
    }

    [Test]
    public async Task QueuedRequest_WhenSettingsCannotBeRead_ShouldFailTheRow()
    {
        await RequestAsync(NewInstance().Web);
        Configs.Failure = new InvalidOperationException("secret-in-a-message");

        var worker = await PollingAsync();
        await worker.Clock.NextSleepAsync();
        await NextLookAsync(worker);

        var row = Rows().ShouldHaveSingleItem();
        row.State.ShouldBe(BackupRunState.Failed);
        row.Error.ShouldBe(QueuedBackupPoller.SettingsUnreadableError);
        Log.Lines.ShouldNotBeEmpty();
        Log.Lines.ShouldNotContain(line => line.Message.Contains("secret-in-a-message") || line.Exception != null);
    }

    [TestCase(nameof(IQueuedBackupRunStore.NextQueuedAsync))]
    [TestCase(nameof(IQueuedBackupRunStore.TryStartQueuedAsync))]
    public async Task Poller_WhenTheStoreThrows_ShouldWaitAndTryAgain(string method)
    {
        await RequestAsync(NewInstance().Web);
        Store.ThrowOn(method, new InvalidOperationException("The store is away."));
        var worker = await PollingAsync();
        await worker.Clock.NextSleepAsync();
        // The next sleep starts only once the look that threw is over, and never if the poller died of it.
        await NextLookAsync(worker);
        Probe.StartCount.ShouldBe(0);
        Store.Recover(method);

        Time.Advance(QueuedBackupPoller.PollInterval);

        await Probe.NextStartAsync();
        await Probe.NextEndAsync();
        Rows().ShouldHaveSingleItem().State.ShouldBe(BackupRunState.Succeeded);
    }

    private static Task<BackupTriggerResult> RequestAsync(QueuedBackupTrigger web)
        => web.RequestAsync(BackupTriggerKind.Manual, Admin, null, CancellationToken.None);

    private async Task<ScheduleInstance> PollingAsync()
    {
        var instance = NewInstance();
        await instance.StartWorkerAsync();
        await instance.StartPollerAsync();
        return instance;
    }

    private async Task NextLookAsync(params ScheduleInstance[] workers)
    {
        Time.Advance(QueuedBackupPoller.PollInterval);
        foreach (var worker in workers)
        {
            await worker.Clock.NextSleepAsync();
        }
    }
}
