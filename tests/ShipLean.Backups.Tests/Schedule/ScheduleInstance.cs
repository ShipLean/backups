using ShipLean.Backups.Runs;
using ShipLean.Backups.Schedule;

namespace ShipLean.Backups.Tests.Schedule;

// One process's backup pieces, built by hand over the fixture's shared store and lock: its own queue, triggers, worker,
// schedule and poller, on its own WatchedClock. The worker runs a ProbeJob in a scope per run.
public sealed class ScheduleInstance : IAsyncDisposable
{
    private bool _workerStarted;
    private bool _scheduleStarted;
    private bool _pollerStarted;

    public ScheduleInstance(BackupScheduleFixture fixture)
    {
        Clock = new WatchedClock(fixture.Time);
        var queue = Queue = new BackupQueue();
        Trigger = new InProcessBackupTrigger(
            fixture.Configs, fixture.Coordinator, fixture.Store, queue, fixture.Time, fixture.Log.For<InProcessBackupTrigger>());
        Web = new QueuedBackupTrigger(fixture.Configs, fixture.Store, fixture.Time);
        Worker = new BackupWorker(
            queue, new ProbeScopes(fixture.Probe, fixture.Store, fixture.Time), fixture.Store, fixture.Time, fixture.Log.For<BackupWorker>());
        Schedule = new BackupScheduleService(
            fixture.Configs, fixture.Store, Trigger, new AbandonedRuns(fixture.Store, fixture.Lock, fixture.Time),
            new ShipLean.Backups.Rules.BackupCron(Clock), Clock, fixture.Log.For<BackupScheduleService>());
        Poller = new QueuedBackupPoller(fixture.Configs, fixture.Store, Trigger, Clock, fixture.Log.For<QueuedBackupPoller>());
    }

    public WatchedClock Clock { get; }

    public BackupQueue Queue { get; }

    public InProcessBackupTrigger Trigger { get; }

    public QueuedBackupTrigger Web { get; }

    public BackupWorker Worker { get; }

    public BackupScheduleService Schedule { get; }

    public QueuedBackupPoller Poller { get; }

    public async Task StartWorkerAsync()
    {
        _workerStarted = true;
        await Worker.StartAsync(CancellationToken.None);
    }

    public async Task StartScheduleAsync()
    {
        _scheduleStarted = true;
        await Schedule.StartAsync(CancellationToken.None);
    }

    public async Task StartPollerAsync()
    {
        _pollerStarted = true;
        await Poller.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        if (_scheduleStarted)
        {
            await Schedule.StopAsync(CancellationToken.None);
        }
        if (_pollerStarted)
        {
            await Poller.StopAsync(CancellationToken.None);
        }
        if (_workerStarted)
        {
            await Worker.StopAsync(CancellationToken.None);
        }
    }
}
