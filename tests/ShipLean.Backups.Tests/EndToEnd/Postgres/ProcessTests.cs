using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ShipLean.Backups.Runs;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// Several processes of the app on one database: the real coordinator, lock and store.
[TestFixture]
public class ProcessTests
{
    private ConsumerDatabase _app = null!;

    [SetUp]
    public async Task CreateApp()
    {
        _app = await ConsumerDatabase.CreateAsync();
        await _app.AddFileAsync("attachments/a", "text/plain", "a"u8.ToArray());
        await _app.AddFileAsync("attachments/b", "text/plain", "b"u8.ToArray());
    }

    [TearDown]
    public async Task RemoveApp() => await _app.DisposeAsync();

    [Test]
    public async Task BackupNow_WhenWebAndWorkerAreSeparateHosts_ShouldRunInTheWorker()
    {
        await using var web = await ConsumerApp.StartAsync(_app, AppRuns.Web);
        var asked = await web.BackUpNowAsync();
        var again = await web.Trigger.RequestAsync(BackupTriggerKind.Manual, "bob", null, CancellationToken.None);
        var waiting = await web.RowAsync(asked.Id);
        var before = await Restore.KeysAsync(_app.Bucket);

        await using var worker = await ConsumerApp.StartAsync(_app, AppRuns.Worker);
        var finished = await worker.Runs.NextAsync();

        web.HostedServices.ShouldNotContain(type => type.Assembly == typeof(IBackupTrigger).Assembly);
        worker.HostedServices.ShouldContain(type => type.Assembly == typeof(IBackupTrigger).Assembly);
        again.Refusal.ShouldBe(BackupRefusal.Busy);
        waiting.State.ShouldBe(BackupRunState.Queued);
        before.ShouldBeEmpty();
        finished.RunId.ShouldBe(asked.Id);
        finished.Succeeded.ShouldBeTrue(worker.Log.Text);
        web.Runs.HasMore.ShouldBeFalse();
        var row = await web.RowAsync(asked.Id);
        (row.State, row.RequestedBy, row.FilesCopied).ShouldBe((BackupRunState.Succeeded, "alice", 2));
        (await Restore.KeysAsync(_app.Bucket)).ShouldContain(row.DatabaseObjectKey!);
    }

    [Test]
    public async Task Lock_WhenHeldByAnotherHost_ShouldRefuseItsBackUpNow()
    {
        await using var one = await ConsumerApp.StartAsync(_app);
        await using var two = await ConsumerApp.StartAsync(_app);
        one.Gate.Closed = true;
        var going = await one.BackUpNowAsync();
        await one.Gate.Reached;

        var asked = await two.Trigger.RequestAsync(BackupTriggerKind.Manual, "bob", null, CancellationToken.None);
        var during = await two.RowAsync(going.Id);
        one.Gate.Release();
        var finished = await one.Runs.NextAsync();

        asked.Refusal.ShouldBe(BackupRefusal.Busy, two.Log.Text);
        during.State.ShouldBe(BackupRunState.Running);
        finished.Succeeded.ShouldBeTrue(one.Log.Text);
        var row = (await two.Store.RecentAsync(100, CancellationToken.None)).ShouldHaveSingleItem();
        (row.Id, row.State).ShouldBe((going.Id, BackupRunState.Succeeded));
    }

    [Test]
    public async Task Lock_WhenLostInTheMiddle_ShouldStopTheRunAndLeaveTheNewOneAlone()
    {
        await using var one = await ConsumerApp.StartAsync(_app);
        await using var two = await ConsumerApp.StartAsync(_app);
        one.Gate.Closed = true;
        two.Gate.Closed = true;
        var lost = await one.BackUpNowAsync();
        await one.Gate.Reached;

        await Worlds.KillLockHolderAsync(_app);
        var next = await two.BackUpNowAsync();
        await two.Gate.Reached;
        // The first host finds out at its next check of the lock.
        await Worlds.WaitUntilAsync(() => Task.FromResult(one.Gate.Cancelled.IsCompleted));

        var running = await two.RowAsync(next.Id);
        var closed = await one.RowAsync(lost.Id);
        one.Gate.Release();
        var ended = await one.Runs.NextAsync();

        ended.Succeeded.ShouldBeFalse();
        (closed.State, closed.Error).ShouldBe((BackupRunState.Failed, AbandonedRuns.Error));
        (await one.RowAsync(lost.Id)).ShouldBe(closed);
        running.State.ShouldBe(BackupRunState.Running);
        (await two.RowAsync(next.Id)).ShouldBe(running);
        one.Gate.Opened.Count.ShouldBe(1);
        (await Restore.KeysAsync(_app.Bucket)).ShouldNotContain(key => key.Contains("/attachments/", StringComparison.Ordinal), one.Log.Text);

        two.Gate.Release();
        (await two.Runs.NextAsync()).Succeeded.ShouldBeTrue(two.Log.Text);
        var done = await two.RowAsync(next.Id);
        (done.State, done.FilesCopied).ShouldBe((BackupRunState.Succeeded, 2));
    }

    // A killed worker does nothing more: its clock stands still, so it neither polls nor checks its lock again.
    [Test]
    public async Task BackupNow_WhenTheWorkerWasKilledInARun_ShouldWorkAgain()
    {
        await using var web = await ConsumerApp.StartAsync(_app, AppRuns.Web);
        var lost = await web.BackUpNowAsync();
        await using var killed = await ConsumerApp.StartAsync<PostgresRunStore>(
            _app, AppRuns.Worker, new FakeTimeProvider(TimeProvider.System.GetUtcNow()), backups => backups.Services.AddSingleton(new FileGate { Closed = true }));
        await killed.Gate.Reached;
        await Worlds.KillLockHolderAsync(_app);
        var refused = await web.Trigger.RequestAsync(BackupTriggerKind.Manual, "alice", null, CancellationToken.None);

        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        await using var restarted = await ConsumerApp.StartAsync(_app, AppRuns.Worker, clock);
        await Worlds.AdvanceUntilAsync(clock, TimeSpan.FromSeconds(10), async () => (await web.RowAsync(lost.Id)).State != BackupRunState.Running);
        var closed = await web.RowAsync(lost.Id);
        var asked = await web.BackUpNowAsync();
        await Worlds.AdvanceUntilAsync(clock, TimeSpan.FromSeconds(2), async () => (await web.RowAsync(asked.Id)).State != BackupRunState.Queued);
        var finished = await restarted.Runs.NextAsync();

        refused.Refusal.ShouldBe(BackupRefusal.Busy);
        (closed.State, closed.Error).ShouldBe((BackupRunState.Failed, AbandonedRuns.Error));
        finished.RunId.ShouldBe(asked.Id);
        finished.Succeeded.ShouldBeTrue(restarted.Log.Text);
    }

    [Test]
    public async Task Schedule_WhenTwoHostsShareADatabase_ShouldRunOnce()
    {
        var start = new DateTimeOffset(TimeProvider.System.GetUtcNow().UtcDateTime.Date.AddDays(1).AddHours(3).AddSeconds(-30), TimeSpan.Zero);
        var due = start.AddSeconds(30);
        var clock = new FakeTimeProvider(start);
        var rendezvous = new Rendezvous();
        await _app.SaveSettingsAsync(enabled: true, savedAt: start);
        await using var one = await ScheduledAsync(clock, rendezvous);
        await using var two = await ScheduledAsync(clock, rendezvous);
        await Worlds.WaitUntilAsync(() => Task.FromResult(((RacingRunStore)one.Store).Reads > 0 && ((RacingRunStore)two.Store).Reads > 0));
        rendezvous.Armed = true;

        await Worlds.AdvanceUntilAsync(clock, TimeSpan.FromSeconds(10), () => Task.FromResult(rendezvous.Held >= 2));
        await Worlds.WaitUntilAsync(async () => (await one.Store.LastSuccessAsync(CancellationToken.None)) is not null);
        await Worlds.WaitUntilAsync(async () => await Worlds.LockHoldersAsync(_app) == 0);
        // The second host now asks for the occurrence it saw as due, after the first has run it.
        var second = rendezvous.Second.ShouldNotBeNull();
        var seen = second.Reads;
        rendezvous.Release();
        // Only that host's own next read shows that it has had its answer.
        await Worlds.AdvanceUntilAsync(clock, TimeSpan.FromSeconds(10), () => Task.FromResult(second.Reads > seen));

        var rows = await one.Store.RecentAsync(100, CancellationToken.None);
        var row = rows.ShouldHaveSingleItem(one.Log.Text + two.Log.Text);
        (row.Trigger, row.State, row.ScheduledFor).ShouldBe((BackupTriggerKind.Scheduled, BackupRunState.Succeeded, due));
        (await Restore.KeysAsync(_app.Bucket))
            .Where(key => key.StartsWith("backups/e2e/database/", StringComparison.Ordinal))
            .ShouldBe([row.DatabaseObjectKey!]);
    }

    private Task<ConsumerApp> ScheduledAsync(FakeTimeProvider clock, Rendezvous rendezvous) =>
        ConsumerApp.StartAsync<RacingRunStore>(_app, AppRuns.InProcess, clock, backups => backups.Services.AddSingleton(rendezvous));
}
