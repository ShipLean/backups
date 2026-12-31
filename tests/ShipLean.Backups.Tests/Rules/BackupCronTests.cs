using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ShipLean.Backups.Rules;

namespace ShipLean.Backups.Tests.Rules;

// The backup schedule's cron rules: 5 fields, UTC, at least an hour apart over the next 400 days.
[TestFixture]
public class BackupCronTests
{
    // The instant the pinned backup-cron-preview.json examples are computed against.
    private static readonly DateTimeOffset PinnedNow = new(2026, 10, 24, 14, 0, 0, TimeSpan.Zero);

    // Midnight on the 1st of a month, for the monthly schedule below; only fake clocks read it.
    private static readonly DateTimeOffset FirstOfMonth = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private static BackupCron Schedule() => new(new FakeTimeProvider(PinnedNow));

    [Test]
    public void Preview_WhenDaily_ShouldListFiveUtcRuns()
    {
        var preview = Schedule().Preview("0 2 * * *", PinnedNow);

        preview.Valid.ShouldBeTrue();
        preview.Error.ShouldBeNull();
        preview.NextRuns.ShouldBe([.. Enumerable.Range(25, 5).Select(day => new DateTimeOffset(2026, 10, day, 2, 0, 0, TimeSpan.Zero))]);
        preview.NextRuns.ShouldAllBe(run => run.Offset == TimeSpan.Zero);
    }

    [TestCase("0 2 * *", BackupCron.WrongFieldsError)]
    [TestCase("0 2 * * * *", BackupCron.WrongFieldsError)]
    [TestCase("", BackupCron.WrongFieldsError)]
    [TestCase("@daily", BackupCron.WrongFieldsError)]
    [TestCase("61 2 * * *", BackupCron.InvalidError)]
    [TestCase("0 2 * * mon-", BackupCron.InvalidError)]
    [TestCase("0 0,30 1 * *", BackupCron.InvalidError)]
    public void Preview_WhenInvalid_ShouldReturnError(string cron, string error)
    {
        var preview = Schedule().Preview(cron, PinnedNow);

        preview.ShouldBe(new BackupCronPreview(false, error, null, []), new CronPreviewComparer());
    }

    [Test]
    public void Validate_WhenEveryMinute_ShouldRefuse()
    {
        Schedule().Validate("* * * * *").ShouldBe(BackupCron.TooOftenError);
    }

    // On the 1st of each month only, 30 minutes apart. From 00:15 on the 1st, the first gap (00:30 to Dec 1 00:00) is a
    // month long and the 30-minute gap comes second, so a check of the first gap alone would allow it.
    [Test]
    public void Validate_WhenGapShortOnlyLater_ShouldRefuse()
    {
        var now = FirstOfMonth.AddMinutes(15);
        var schedule = new BackupCron(new FakeTimeProvider(now));

        schedule.Preview("0,30 0 1 * *", now, 3).NextRuns.ShouldBe(
        [
            FirstOfMonth.AddMinutes(30),
            FirstOfMonth.AddMonths(1),
            FirstOfMonth.AddMonths(1).AddMinutes(30),
        ]);
        schedule.Validate("0,30 0 1 * *").ShouldBe(BackupCron.TooOftenError);
    }

    // Once a year, 30 minutes apart, still inside the 400-day horizon from late October.
    [Test]
    public void Validate_WhenGapShortOnceAYear_ShouldRefuse()
    {
        Schedule().Validate("0,30 3 9 9 *").ShouldBe(BackupCron.TooOftenError);
    }

    [TestCase("0 * * * *")]
    [TestCase("0 2 * * *")]
    [TestCase("0 0,1 * * *")]
    [TestCase("15 3 * * 1-5")]
    public void Validate_WhenAnHourOrMoreApart_ShouldAllow(string cron)
    {
        Schedule().Validate(cron).ShouldBeNull();
    }

    [Test]
    public void Validate_WhenNeverRunsInHorizon_ShouldRefuse()
    {
        Schedule().Validate("0 0 30 2 *").ShouldBe(BackupCron.NeverError);
    }

    [TestCase("0 2 * * *", "At 02:00")]
    [TestCase("*/30 * * * *", "Every 30 minutes")]
    [TestCase("30 14 * * 1", "At 14:30, only on Monday")]
    public void Preview_WhenValid_ShouldDescribeInEnglish(string cron, string description)
    {
        Schedule().Preview(cron, PinnedNow).Description.ShouldBe(description);
    }

    [Test]
    public void Next_WhenAfterGiven_ShouldReturnFollowingOccurrence()
    {
        var schedule = Schedule();

        schedule.Next("0 2 * * *", new DateTimeOffset(2026, 10, 24, 2, 0, 0, TimeSpan.Zero)).ShouldBe(new DateTimeOffset(2026, 10, 25, 2, 0, 0, TimeSpan.Zero));
        schedule.Next("0 2 * * *", new DateTimeOffset(2026, 10, 24, 1, 59, 0, TimeSpan.Zero)).ShouldBe(new DateTimeOffset(2026, 10, 24, 2, 0, 0, TimeSpan.Zero));
        schedule.Next("0 2 * * *", new DateTimeOffset(2026, 10, 24, 11, 0, 0, TimeSpan.FromHours(9))).ShouldBe(new DateTimeOffset(2026, 10, 25, 2, 0, 0, TimeSpan.Zero));
        schedule.Next("0 2 * *", PinnedNow).ShouldBeNull();
    }

    // The answers for three schedules at PinnedNow, as recorded from the engine this one was taken from.
    [TestCaseSource(nameof(PinnedExamples))]
    public void Preview_WhenPinnedExample_ShouldMatchPinnedShape(string cron, BackupCronPreview pinned)
    {
        var preview = Schedule().Preview(cron, PinnedNow);

        preview.ShouldBe(pinned, new CronPreviewComparer());
    }

    [Test]
    public void AddBackups_WhenCalled_ShouldRegisterTheCron()
    {
        var services = new ServiceCollection();

        services.AddBackups(new BackupsOptions("my-app", "My App", "MYAPP_BACKUP_"));

        using var provider = (ServiceProvider)new DefaultServiceProviderFactory().CreateServiceProvider(services);
        provider.GetRequiredService<IBackupCron>().ShouldBeOfType<BackupCron>();
    }

    private static IEnumerable<TestCaseData> PinnedExamples()
    {
        yield return new TestCaseData("0 2 * * *", new BackupCronPreview(
            true, null, "At 02:00", [.. Enumerable.Range(25, 5).Select(day => new DateTimeOffset(2026, 10, day, 2, 0, 0, TimeSpan.Zero))]));
        yield return new TestCaseData("0 2 * *", new BackupCronPreview(
            false, "Enter 5 fields: minute, hour, day of month, month and day of week.", null, []));
        yield return new TestCaseData("*/30 * * * *", new BackupCronPreview(
            false, "Runs must be at least 1 hour apart.", "Every 30 minutes",
            [.. Enumerable.Range(1, 5).Select(half => PinnedNow.AddMinutes(30 * half))]));
    }

    private sealed class CronPreviewComparer : IEqualityComparer<BackupCronPreview>
    {
        public bool Equals(BackupCronPreview? x, BackupCronPreview? y)
            => x is not null && y is not null && x.Valid == y.Valid && x.Error == y.Error && x.Description == y.Description && x.NextRuns.SequenceEqual(y.NextRuns);

        public int GetHashCode(BackupCronPreview obj) => obj.Valid.GetHashCode();
    }
}
