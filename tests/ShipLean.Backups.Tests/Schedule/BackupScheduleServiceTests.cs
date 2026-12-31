using Microsoft.Extensions.Logging;
using ShipLean.Backups.Runs;
using ShipLean.Backups.Schedule;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Schedule;

// BackupScheduleService on a fake clock. The saved config is hourly at :00, saved at 14:00, so the first occurrence is
// 15:00. Each test waits for the service's sleeps (WatchedClock) rather than for time to pass: a sleep starts only when a
// tick has finished.
[TestFixture]
public class BackupScheduleServiceTests : BackupScheduleFixture
{
    private static readonly DateTimeOffset Three = Start.AddHours(1);
    private static readonly DateTimeOffset Four = Start.AddHours(2);

    [Test]
    public async Task Schedule_WhenDue_ShouldStartOneScheduledRun()
    {
        var instance = await StartedAsync();
        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);

        Time.Advance(TimeSpan.FromHours(1));

        var (run, _) = await Probe.NextStartAsync();
        run.Trigger.ShouldBe(BackupTriggerKind.Scheduled);
        run.ScheduledFor.ShouldBe(Three);
        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);
        await Probe.NextEndAsync();
        Time.Advance(BackupScheduleService.PollInterval);
        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);
        Probe.StartCount.ShouldBe(1);
        var row = Rows().ShouldHaveSingleItem();
        row.State.ShouldBe(BackupRunState.Succeeded);
        row.ScheduledFor.ShouldBe(Three);
    }

    [Test]
    public async Task Schedule_WhenTwoServicesShareDatabase_ShouldStartOccurrenceOnce()
    {
        var first = await StartedAsync();
        var second = await StartedAsync();
        await first.Clock.NextSleepAsync();
        await second.Clock.NextSleepAsync();

        Time.Advance(TimeSpan.FromHours(1));

        await Probe.NextStartAsync();
        await Probe.NextEndAsync();
        // The one that lost either saw the occurrence taken, or found the lock held and retries in 5 minutes.
        var sleeps = new[] { await first.Clock.NextSleepAsync(), await second.Clock.NextSleepAsync() };
        if (sleeps.Contains(BackupScheduleService.BusyRetry))
        {
            Time.Advance(BackupScheduleService.BusyRetry);
            var retried = sleeps[0] == BackupScheduleService.BusyRetry ? first : second;
            (await retried.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);
        }
        Probe.StartCount.ShouldBe(1);
        var row = Rows().ShouldHaveSingleItem();
        row.ScheduledFor.ShouldBe(Three);
        row.State.ShouldBe(BackupRunState.Succeeded);
    }

    [Test]
    public async Task Schedule_WhenDisabled_ShouldNotStart()
    {
        Configs.Config = Config(enabled: false);
        var instance = await StartedAsync();
        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);

        Time.Advance(TimeSpan.FromHours(1));

        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);
        Probe.StartCount.ShouldBe(0);
        Rows().ShouldBeEmpty();
    }

    [Test]
    public async Task Schedule_WhenCronChanged_ShouldUseNewCron()
    {
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();
        Configs.Config = Config(cron: "30 * * * *", updatedAt: Start.AddMinutes(5));

        Time.Advance(TimeSpan.FromMinutes(30));

        var (run, snapshot) = await Probe.NextStartAsync();
        run.ScheduledFor.ShouldBe(Start.AddMinutes(30));
        snapshot.Cron.ShouldBe("30 * * * *");
        // Next is 15:30, an hour away: it sleeps the minute.
        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);
    }

    [Test]
    public async Task Schedule_WhenBusyAtDue_ShouldRetryInFiveMinutes()
    {
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();
        var held = await HoldLockAsync();
        Time.Advance(TimeSpan.FromHours(1));

        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.BusyRetry);
        await held.DisposeAsync();
        Time.Advance(BackupScheduleService.BusyRetry - TimeSpan.FromSeconds(1));
        Probe.StartCount.ShouldBe(0);
        Time.Advance(TimeSpan.FromSeconds(1));

        var (run, _) = await Probe.NextStartAsync();
        run.ScheduledFor.ShouldBe(Three);
        run.StartedAt.ShouldBe(Three.AddMinutes(5));
    }

    [Test]
    public async Task Schedule_WhenBusyPastNextOccurrence_ShouldRecordSkippedAndAdvance()
    {
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();
        var held = await HoldLockAsync();
        Time.Advance(TimeSpan.FromHours(1));
        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.BusyRetry);

        // Still busy when 16:00 comes: 15:00 is skipped, and 16:00 is retried in turn.
        Time.Advance(TimeSpan.FromHours(1));

        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.BusyRetry);
        (await Store.LatestOccurrenceAsync(CancellationToken.None)).ShouldBe(Three);
        var skipped = Rows().ShouldHaveSingleItem();
        skipped.State.ShouldBe(BackupRunState.Skipped);
        skipped.ScheduledFor.ShouldBe(Three);
        skipped.PassphraseGeneration.ShouldBe(0);
        skipped.DestinationId.ShouldBeNull();
        await held.DisposeAsync();
        Time.Advance(BackupScheduleService.BusyRetry);
        var (run, _) = await Probe.NextStartAsync();
        run.ScheduledFor.ShouldBe(Four);
        Probe.StartCount.ShouldBe(1);
    }

    [Test]
    public async Task Schedule_WhenRestartedAfterSkip_ShouldTargetFollowingOccurrence()
    {
        var before = await StartedAsync();
        await before.Clock.NextSleepAsync();
        var held = await HoldLockAsync();
        Time.Advance(TimeSpan.FromHours(1));
        await before.Clock.NextSleepAsync();
        Time.Advance(TimeSpan.FromHours(1));
        await before.Clock.NextSleepAsync();
        await StopAsync(before);
        await held.DisposeAsync();

        var after = await StartedAsync();

        var (run, _) = await Probe.NextStartAsync();
        run.ScheduledFor.ShouldBe(Four);
        (await after.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);
        await Probe.NextEndAsync();
        Probe.StartCount.ShouldBe(1);
        Rows().Select(r => (r.ScheduledFor, r.State)).ShouldBe([(Three, BackupRunState.Skipped), (Four, BackupRunState.Succeeded)]);
    }

    [Test]
    public async Task Clock_WhenJumpingNinetyDays_ShouldNotReplayEveryTick()
    {
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();
        var readsBefore = Configs.Reads;

        Time.Advance(TimeSpan.FromDays(90));

        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);
        var (run, _) = await Probe.NextStartAsync();
        await Probe.NextEndAsync();
        var newest = Start.AddDays(90);
        run.ScheduledFor.ShouldBe(newest);
        // One tick: the schedule reads the settings once, and the trigger once.
        (Configs.Reads - readsBefore).ShouldBe(2);
        instance.Clock.UnreadSleeps.ShouldBe(0);
        Probe.StartCount.ShouldBe(1);
        // One row for everything that was missed, and one for the run.
        Rows().Select(r => r.ScheduledFor).Order().ShouldBe([newest.AddHours(-1), newest]);
    }

    [Test]
    public async Task Schedule_WhenTheCronNeverComes_ShouldWarnOncePerSave()
    {
        Configs.Config = Config(cron: "0 0 31 2 *");
        var instance = await StartedAsync();
        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);

        await TickAsync(instance);
        await TickAsync(instance);
        Warnings().Count.ShouldBe(1);

        Configs.Config = Config(cron: "not a cron", updatedAt: Start.AddMinutes(1));
        await TickAsync(instance);
        await TickAsync(instance);

        Warnings().Count.ShouldBe(2);
        Warnings().ShouldNotContain(line => line.Contains("not a cron"));
        Rows().ShouldBeEmpty();
        Probe.StartCount.ShouldBe(0);
    }

    [TestCase(nameof(IBackupRunStore.LatestOccurrenceAsync))]
    [TestCase(nameof(IBackupRunStore.TryAddRunningAsync))]
    public async Task Schedule_WhenTheStoreThrows_ShouldWaitAndTryAgain(string method)
    {
        Store.ThrowOn(method, new InvalidOperationException("secret-in-a-message"));
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();
        Time.Advance(TimeSpan.FromHours(1));
        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);
        Probe.StartCount.ShouldBe(0);
        (await LockIsFreeAsync()).ShouldBeTrue();
        Store.Recover(method);

        Time.Advance(BackupScheduleService.PollInterval);

        var (run, _) = await Probe.NextStartAsync();
        run.ScheduledFor.ShouldBe(Three);
        var errors = Log.Lines.Where(line => line.Level == LogLevel.Error).ToList();
        errors.ShouldNotBeEmpty();
        errors.ShouldAllBe(line => line.Exception == null && line.Message.Contains(nameof(InvalidOperationException)));
        errors.ShouldNotContain(line => line.Message.Contains("secret-in-a-message"));
    }

    [Test]
    public async Task Schedule_WhenTheSettingsCannotBeRead_ShouldWaitAndTryAgain()
    {
        Configs.Failure = new InvalidOperationException("unreadable");
        var instance = await StartedAsync();
        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);
        Configs.Failure = null;

        Time.Advance(TimeSpan.FromHours(1));

        var (run, _) = await Probe.NextStartAsync();
        run.ScheduledFor.ShouldBe(Three);
    }

    // An app that is off at night makes up the night's run when it starts, also after a clock that was once ahead.
    [Test]
    public async Task Schedule_WhenAClockWasAheadAndTheAppIsOffAtNight_ShouldRunOnceEachMorning()
    {
        var ahead = Start.AddYears(10);
        await Store.RecordSkippedAsync(BackupRuns.Skipped(ahead, ahead), CancellationToken.None);
        Configs.Config = Config(cron: "0 2 * * *");

        for (var day = 0; day < 5; day++)
        {
            Time.Advance(TimeSpan.FromDays(1));
            var instance = await StartedAsync();
            await instance.Clock.NextSleepAsync();
            await Probe.NextEndAsync();
            await StopAsync(instance);
        }

        var first = new DateTimeOffset(2026, 10, 25, 2, 0, 0, TimeSpan.Zero);
        Rows().Where(r => r.State == BackupRunState.Succeeded).Select(r => r.ScheduledFor)
            .ShouldBe(Enumerable.Range(0, 5).Select(day => (DateTimeOffset?)first.AddDays(day)));
    }

    [Test]
    public async Task Schedule_WhenAClockWasTenYearsAhead_ShouldKeepRunningDaily()
    {
        var ahead = Start.AddYears(10);
        await Store.RecordSkippedAsync(BackupRuns.Skipped(ahead, ahead), CancellationToken.None);
        Configs.Config = Config(cron: "0 15 * * *");
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();

        for (var day = 0; day < 60; day++)
        {
            Time.Advance(TimeSpan.FromDays(1));
            await instance.Clock.NextSleepAsync();
            await Probe.NextEndAsync();
        }

        Probe.StartCount.ShouldBe(60);
        Rows().Where(r => r.State == BackupRunState.Succeeded).Select(r => r.ScheduledFor)
            .ShouldBe(Enumerable.Range(0, 60).Select(day => (DateTimeOffset?)Three.AddDays(day)));
        Warnings().Count.ShouldBe(1);
    }

    [Test]
    public async Task Schedule_WhenSavedAfterTheLastOccurrence_ShouldRunNothingFromBefore()
    {
        var weekAgo = Start.AddDays(-7);
        await Store.RecordSkippedAsync(BackupRuns.Skipped(weekAgo, weekAgo), CancellationToken.None);
        var instance = await StartedAsync();

        await instance.Clock.NextSleepAsync();

        Probe.StartCount.ShouldBe(0);
        Rows().ShouldHaveSingleItem();
        Time.Advance(TimeSpan.FromHours(1));
        var (run, _) = await Probe.NextStartAsync();
        run.ScheduledFor.ShouldBe(Three);
    }

    [Test]
    public async Task KilledWorker_WhenTheScheduleIsOff_ShouldLetBackUpNowThroughAfterTwoLooks()
    {
        Configs.Config = Config(enabled: false);
        await Store.TryAddRunningAsync(BackupRuns.Running(Start), CancellationToken.None);
        var web = NewInstance().Web;
        (await web.RequestAsync(BackupTriggerKind.Manual, null, null, CancellationToken.None)).Refusal.ShouldBe(BackupRefusal.Busy);
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();
        Rows().ShouldHaveSingleItem().State.ShouldBe(BackupRunState.Running);

        await TickAsync(instance);

        var row = Rows().ShouldHaveSingleItem();
        row.State.ShouldBe(BackupRunState.Failed);
        row.Error.ShouldBe(AbandonedRuns.Error);
        (await LockIsFreeAsync()).ShouldBeTrue();
        (await web.RequestAsync(BackupTriggerKind.Manual, null, null, CancellationToken.None)).Run.ShouldNotBeNull();
    }

    [Test]
    public async Task LiveRun_WhenTheScheduleLooks_ShouldNeverBeClosed()
    {
        Configs.Config = Config(enabled: false);
        await Store.TryAddRunningAsync(BackupRuns.Running(Start), CancellationToken.None);
        var held = await HoldLockAsync();
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();

        await TickAsync(instance);
        await TickAsync(instance);

        Rows().ShouldHaveSingleItem().State.ShouldBe(BackupRunState.Running);
        await held.DisposeAsync();
    }

    [Test]
    public async Task Run_WhenItsLockComesBackBetweenTwoLooks_ShouldBeLeftAlone()
    {
        Configs.Config = Config(enabled: false);
        await Store.TryAddRunningAsync(BackupRuns.Running(Start), CancellationToken.None);
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();
        var held = await HoldLockAsync();
        await TickAsync(instance);
        await held.DisposeAsync();

        await TickAsync(instance);

        Rows().ShouldHaveSingleItem().State.ShouldBe(BackupRunState.Running);
        await TickAsync(instance);
        Rows().ShouldHaveSingleItem().State.ShouldBe(BackupRunState.Failed);
    }

    [Test]
    public async Task Run_WhenFirstSeenAtTheSecondLook_ShouldWaitForAThird()
    {
        Configs.Config = Config(enabled: false);
        var first = BackupRuns.Running(Start);
        await Store.TryAddRunningAsync(first, CancellationToken.None);
        var instance = await StartedAsync();
        await instance.Clock.NextSleepAsync();
        await Store.SucceedAsync(first.Id, new BackupOutcome(0, 0, 0), Start, CancellationToken.None);
        var second = BackupRuns.Running(Start.AddSeconds(1));
        await Store.TryAddRunningAsync(second, CancellationToken.None);

        await TickAsync(instance);

        Store.Rows.Single(r => r.Id == second.Id).State.ShouldBe(BackupRunState.Running);
        await TickAsync(instance);
        Store.Rows.Single(r => r.Id == second.Id).State.ShouldBe(BackupRunState.Failed);
    }

    [Test]
    public async Task Schedule_WhenTheLookForAbandonedRunsThrows_ShouldStillTick()
    {
        Store.ThrowOn(nameof(IBackupRunStore.RunningAsync), new InvalidOperationException("secret-in-a-message"));
        var instance = await StartedAsync();

        (await instance.Clock.NextSleepAsync()).ShouldBe(BackupScheduleService.PollInterval);

        Configs.Reads.ShouldBe(1);
        var error = Log.Lines.Where(line => line.Level == LogLevel.Error).ShouldHaveSingleItem();
        error.Message.ShouldContain(nameof(InvalidOperationException));
        error.Message.ShouldNotContain("secret-in-a-message");
    }

    private IReadOnlyList<string> Warnings() => [.. Log.Lines.Where(line => line.Level == LogLevel.Warning).Select(line => line.Message)];

    private async Task TickAsync(ScheduleInstance instance)
    {
        Time.Advance(BackupScheduleService.PollInterval);
        await instance.Clock.NextSleepAsync();
    }

    private async Task<ScheduleInstance> StartedAsync()
    {
        var instance = NewInstance();
        await instance.StartWorkerAsync();
        await instance.StartScheduleAsync();
        return instance;
    }

    // Another run (a Back up now elsewhere) holds the lock until the test disposes it.
    private async Task<IBackupLease> HoldLockAsync() => (await Lock.TryTakeAsync(CancellationToken.None)).ShouldNotBeNull();
}
