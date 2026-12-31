using Microsoft.Extensions.Time.Testing;
using ShipLean.Backups.Rules;

namespace ShipLean.Backups.Tests.Rules;

// The health line of an app's Backups page: the first state that applies wins.
[TestFixture]
public class BackupHealthRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 14, 0, 0, TimeSpan.Zero);

    // Daily at 02:00 UTC, saved well before the runs below.
    private static readonly BackupScheduleState Daily = new(true, "0 2 * * *", Now.AddDays(-10));

    private static readonly BackupCron Cron = new(new FakeTimeProvider(Now));

    private static BackupRun Run(BackupRunState state, DateTimeOffset startedAt) => new(
        Guid.NewGuid(), BackupTriggerKind.Scheduled, state, startedAt, startedAt, null, null, 1, null, null, null, null, null, null,
        null, "host", "destination");

    private static BackupHealth Health(
        BackupScheduleState? settings, IReadOnlyList<BackupRun> recent, bool lockHeld = false, BackupRun? lastSuccess = null,
        DateTimeOffset? now = null)
        => BackupHealthRule.Compute(settings, recent, lockHeld, lastSuccess, Cron, now ?? Now);

    [Test]
    public void Health_WhenNothingSaved_ShouldBeNotConfigured()
    {
        var health = Health(null, [Run(BackupRunState.Queued, Now.AddHours(-1))], lockHeld: true);

        health.ShouldBe(BackupHealth.NotConfigured);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Health_WhenQueuedForOverFiveMinutes_ShouldBeWaitingForWorker(bool lockHeld)
    {
        var running = Run(BackupRunState.Running, Now.AddHours(-1));

        var health = Health(Daily, [Run(BackupRunState.Queued, Now.AddMinutes(-5).AddSeconds(-1)), running], lockHeld);

        health.ShouldBe(BackupHealth.WaitingForWorker);
    }

    [TestCase(0)]
    [TestCase(300)]
    [TestCase(-60)]
    public void Health_WhenQueuedForLessThanFiveMinutes_ShouldLookAtTheRunBefore(int queuedSecondsAgo)
    {
        var failed = Run(BackupRunState.Failed, Now.AddHours(-1));

        var health = Health(Daily, [Run(BackupRunState.Queued, Now.AddSeconds(-queuedSecondsAgo)), failed]);

        health.ShouldBe(BackupHealth.Failing);
    }

    [Test]
    public void Health_WhenOnlyARunJustQueued_ShouldBeNeverRun()
    {
        var health = Health(Daily with { UpdatedAt = Now.AddMinutes(-2) }, [Run(BackupRunState.Queued, Now.AddMinutes(-1))]);

        health.ShouldBe(BackupHealth.NeverRun);
    }

    [Test]
    public void Health_WhenOlderRunStillQueued_ShouldIgnoreIt()
    {
        var success = Run(BackupRunState.Succeeded, Now.AddHours(-1));

        var health = Health(Daily, [success, Run(BackupRunState.Queued, Now.AddHours(-2))], lastSuccess: success);

        health.ShouldBe(BackupHealth.Ok);
    }

    // A run that has gone on for days is running, not overdue or failing.
    [Test]
    public void Health_WhenARunHoldsTheLock_ShouldBeRunning()
    {
        var success = Run(BackupRunState.Succeeded, Now.AddDays(-4));

        var health = Health(
            Daily,
            [Run(BackupRunState.Running, Now.AddDays(-3)), Run(BackupRunState.Failed, Now.AddDays(-3.5)), success],
            lockHeld: true,
            lastSuccess: success);

        health.ShouldBe(BackupHealth.Running);
    }

    [TestCase(BackupRunState.Failed, true)]
    [TestCase(BackupRunState.Failed, false)]
    [TestCase(BackupRunState.Running, false)]
    public void Health_WhenLastFinishedRunFailed_ShouldBeFailing(BackupRunState state, bool enabled)
    {
        var success = Run(BackupRunState.Succeeded, Now.AddDays(-5));

        var health = Health(Daily with { Enabled = enabled }, [Run(state, Now.AddDays(-4)), success], lastSuccess: success);

        health.ShouldBe(BackupHealth.Failing);
    }

    [Test]
    public void Health_WhenAnOccurrenceWasMissedByAnHour_ShouldBeOverdue()
    {
        var success = Run(BackupRunState.Succeeded, new DateTimeOffset(2026, 10, 23, 2, 0, 0, TimeSpan.Zero));
        var due = new DateTimeOffset(2026, 10, 24, 2, 0, 0, TimeSpan.Zero);

        var health = Health(Daily, [success], lastSuccess: success, now: due.AddHours(1));

        health.ShouldBe(BackupHealth.Overdue);
        Health(Daily, [success], lastSuccess: success, now: due.AddHours(1).AddSeconds(-1)).ShouldBe(BackupHealth.Ok);
        Health(Daily with { Enabled = false }, [success], lastSuccess: success).ShouldBe(BackupHealth.Ok);
    }

    [Test]
    public void Health_WhenScheduleJustSaved_ShouldNotBeOverdueForEarlierTimes()
    {
        var success = Run(BackupRunState.Succeeded, Now.AddDays(-9));

        var health = Health(Daily with { UpdatedAt = Now.AddMinutes(-1) }, [success], lastSuccess: success);

        health.ShouldBe(BackupHealth.Ok);
    }

    // The schedule is in UTC: the night Europe moves its clocks, the next run is still 24 hours on, whatever offset the
    // times are written in.
    [Test]
    public void Health_WhenClocksChange_ShouldCountInUtc()
    {
        var success = Run(BackupRunState.Succeeded, new DateTimeOffset(2026, 10, 24, 4, 0, 0, TimeSpan.FromHours(2)));
        var due = new DateTimeOffset(2026, 10, 25, 2, 0, 0, TimeSpan.Zero);
        var winter = TimeSpan.FromHours(1);

        var health = Health(Daily, [success], lastSuccess: success, now: due.AddHours(1).ToOffset(winter));

        health.ShouldBe(BackupHealth.Overdue);
        Health(Daily, [success], lastSuccess: success, now: due.AddMinutes(59).ToOffset(winter)).ShouldBe(BackupHealth.Ok);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Health_WhenNoSuccessYet_ShouldBeNeverRun(bool enabled)
    {
        var health = Health(Daily with { Enabled = enabled, UpdatedAt = Now.AddMinutes(-1) }, []);

        health.ShouldBe(BackupHealth.NeverRun);
    }

    [Test]
    public void Health_WhenNeverRunAndOverdue_ShouldBeOverdue()
    {
        var health = Health(Daily, []);

        health.ShouldBe(BackupHealth.Overdue);
    }

    // No backup will ever start by itself, however well the last one went.
    [TestCase("not a cron", true, BackupHealth.Overdue)]
    [TestCase("0 0 31 2 *", true, BackupHealth.Overdue)]
    [TestCase("0 0 31 2 *", false, BackupHealth.Ok)]
    public void Health_WhenTheScheduleNeverComes_ShouldBeOverdue(string cron, bool enabled, BackupHealth expected)
    {
        var success = Run(BackupRunState.Succeeded, Now.AddMinutes(-10));

        var health = Health(Daily with { Cron = cron, Enabled = enabled }, [success], lastSuccess: success);

        health.ShouldBe(expected);
    }

    [Test]
    public void Health_WhenSucceededOnTime_ShouldBeOk()
    {
        var success = Run(BackupRunState.Succeeded, Now.AddHours(-12));

        var health = Health(Daily, [success], lastSuccess: success);

        health.ShouldBe(BackupHealth.Ok);
    }
}
