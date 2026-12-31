using Microsoft.Extensions.Logging;
using ShipLean.Backups.Schedule;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Schedule;

// InProcessBackupTrigger and BackupWorker: Back up now reads the config once, begins the run, returns the Running row and
// leaves the job to the worker, which always releases the lease.
[TestFixture]
public class BackupTriggerTests : BackupScheduleFixture
{
    private const string Admin = "admin";

    [Test]
    public async Task Request_WhenRunning_ShouldRefuseBusy()
    {
        var instance = await WorkingAsync();
        Probe.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await RequestAsync(instance);
        await Probe.NextStartAsync();

        var refused = await RequestAsync(NewInstance());

        refused.Refusal.ShouldBe(BackupRefusal.Busy);
        refused.Run.ShouldBeNull();
        Probe.Gate.SetResult();
        (await Probe.NextEndAsync()).ShouldBe(first.Run!.Id);
        Rows().Count.ShouldBe(1);
    }

    [Test]
    public async Task Request_WhenNotConfigured_ShouldRefuse()
    {
        Configs.Config = null;
        var instance = await WorkingAsync();

        var refused = await RequestAsync(instance);

        refused.Refusal.ShouldBe(BackupRefusal.NotConfigured);
        refused.Run.ShouldBeNull();
        Rows().ShouldBeEmpty();
        Coordinator.Calls.ShouldBe(0);
    }

    [Test]
    public async Task Request_WhenAccepted_ShouldRunJobOnceAndReleaseLease()
    {
        var instance = await WorkingAsync();
        var config = Configs.Config!;

        var result = await RequestAsync(instance);

        var run = result.Run.ShouldNotBeNull();
        result.Refusal.ShouldBeNull();
        run.State.ShouldBe(BackupRunState.Running);
        run.Trigger.ShouldBe(BackupTriggerKind.Manual);
        run.RequestedBy.ShouldBe(Admin);
        var (startedRun, snapshot) = await Probe.NextStartAsync();
        startedRun.Id.ShouldBe(run.Id);
        snapshot.ShouldBeSameAs(config);
        (await Probe.NextEndAsync()).ShouldBe(run.Id);
        Probe.StartCount.ShouldBe(1);
        Rows().ShouldHaveSingleItem().State.ShouldBe(BackupRunState.Succeeded);
        (await LockIsFreeAsync()).ShouldBeTrue();
    }

    [Test]
    public async Task Request_WhenSettingsChangeDuringRun_ShouldKeepSnapshot()
    {
        var instance = await WorkingAsync();
        var original = Configs.Config!;
        Probe.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await RequestAsync(instance);
        var (_, snapshot) = await Probe.NextStartAsync();
        Configs.Config = Config(bucket: "another-bucket", generation: 2, updatedAt: Start.AddMinutes(1));
        Probe.Gate.SetResult();
        await Probe.NextEndAsync();

        Configs.Reads.ShouldBe(1);
        snapshot.ShouldBeSameAs(original);
        Rows().ShouldHaveSingleItem().PassphraseGeneration.ShouldBe(1);
    }

    [Test]
    public async Task Request_WhenStopping_ShouldRefuseAndCloseTheRow()
    {
        var instance = await WorkingAsync();
        await instance.Worker.StopAsync(CancellationToken.None);

        var refused = await RequestAsync(instance);

        refused.Refusal.ShouldBe(BackupRefusal.Stopping);
        refused.Run.ShouldBeNull();
        var row = Rows().ShouldHaveSingleItem();
        row.State.ShouldBe(BackupRunState.Failed);
        row.Error.ShouldBe(InProcessBackupTrigger.WorkerStoppedError);
        (await LockIsFreeAsync()).ShouldBeTrue();
        Probe.StartCount.ShouldBe(0);
    }

    [Test]
    public async Task Worker_WhenJobThrows_ShouldReleaseLeaseAndRunTheNext()
    {
        var instance = await WorkingAsync();
        Probe.Throw = true;

        var run = (await RequestAsync(instance)).Run!;

        (await Probe.NextEndAsync()).ShouldBe(run.Id);
        var row = Rows().ShouldHaveSingleItem();
        row.State.ShouldBe(BackupRunState.Failed);
        row.Error.ShouldBe(BackupWorker.JobThrewError);
        (await LockIsFreeAsync()).ShouldBeTrue();
        Probe.Throw = false;
        var next = (await RequestAsync(instance)).Run.ShouldNotBeNull();
        (await Probe.NextEndAsync()).ShouldBe(next.Id);
    }

    [Test]
    public async Task Worker_WhenTheFailureCannotBeRecorded_ShouldStillReleaseAndGoOn()
    {
        var instance = await WorkingAsync();
        Probe.Throw = true;
        Store.ThrowOn(nameof(IBackupRunStore.FailAsync), new InvalidOperationException("The store is away."));

        var run = (await RequestAsync(instance)).Run!;

        (await Probe.NextEndAsync()).ShouldBe(run.Id);
        (await LockIsFreeAsync()).ShouldBeTrue();
        Probe.Throw = false;
        // The row is still Running, so the next start closes it as abandoned.
        var next = (await RequestAsync(instance)).Run.ShouldNotBeNull();
        (await Probe.NextEndAsync()).ShouldBe(next.Id);
    }

    [Test]
    public async Task Worker_WhenStoppedDuringARun_ShouldRecordItAsStopped()
    {
        var instance = await WorkingAsync();
        Probe.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RequestAsync(instance);
        await Probe.NextStartAsync();

        await StopAsync(instance);

        var row = Rows().ShouldHaveSingleItem();
        row.State.ShouldBe(BackupRunState.Failed);
        row.Error.ShouldBe(BackupWorker.StoppedError);
        (await LockIsFreeAsync()).ShouldBeTrue();
    }

    [Test]
    public async Task Worker_WhenTheScopeFailsToClose_ShouldStillRunTheNext()
    {
        var instance = await WorkingAsync();
        Probe.ThrowOnDispose = true;
        var first = (await RequestAsync(instance)).Run.ShouldNotBeNull();
        (await Probe.NextEndAsync()).ShouldBe(first.Id);
        Probe.ThrowOnDispose = false;

        var second = (await RequestAsync(instance)).Run.ShouldNotBeNull();

        (await Probe.NextEndAsync()).ShouldBe(second.Id);
        Log.Lines.ShouldContain(line => line.Level == LogLevel.Error && line.Message.Contains(first.Id.ToString()));
    }

    [Test]
    public async Task Worker_WhenStoppedWithARunNeverPickedUp_ShouldCloseItAndFreeTheLock()
    {
        var instance = await WorkingAsync();
        Probe.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Keeps the worker busy, under a lock of its own.
        var busy = (await new InMemoryBackupLock().TryTakeAsync(CancellationToken.None)).ShouldNotBeNull();
        instance.Queue.TryEnqueue(new BackupRunRequest(BackupRuns.Running(Start), busy, Config())).ShouldBeTrue();
        await Probe.NextStartAsync();
        var waiting = BackupRuns.Running(Start);
        await Store.TryAddRunningAsync(waiting, CancellationToken.None);
        var held = (await Lock.TryTakeAsync(CancellationToken.None)).ShouldNotBeNull();
        instance.Queue.TryEnqueue(new BackupRunRequest(waiting, held, Config())).ShouldBeTrue();

        await StopAsync(instance);

        var row = Rows().ShouldHaveSingleItem();
        row.State.ShouldBe(BackupRunState.Failed);
        row.Error.ShouldBe(BackupWorker.StoppedError);
        (await LockIsFreeAsync()).ShouldBeTrue();
        Probe.StartCount.ShouldBe(1);
    }

    private static Task<BackupTriggerResult> RequestAsync(ScheduleInstance instance)
        => instance.Trigger.RequestAsync(BackupTriggerKind.Manual, Admin, null, CancellationToken.None);

    private async Task<ScheduleInstance> WorkingAsync()
    {
        var instance = NewInstance();
        await instance.StartWorkerAsync();
        return instance;
    }
}
