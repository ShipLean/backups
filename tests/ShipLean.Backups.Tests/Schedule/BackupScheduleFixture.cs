using Microsoft.Extensions.Time.Testing;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Schedule;

// An empty store and lock per test, a fake clock at Start, a saved hourly config, a probe job, and ScheduleInstances over
// them. Everything an instance started is stopped at tear-down.
public abstract class BackupScheduleFixture
{
    protected const string HourlyCron = "0 * * * *";

    protected static readonly DateTimeOffset Start = new(2026, 10, 24, 14, 0, 0, TimeSpan.Zero);

    private readonly List<ScheduleInstance> _instances = [];

    public FakeTimeProvider Time { get; private set; } = null!;

    public InMemoryBackupRunStore Store { get; private set; } = null!;

    public InMemoryBackupLock Lock { get; private set; } = null!;

    public TestCoordinator Coordinator { get; private set; } = null!;

    public CountingConfigReader Configs { get; private set; } = null!;

    public JobProbe Probe { get; private set; } = null!;

    public RecordingLog Log { get; private set; } = null!;

    [SetUp]
    public void Arrange()
    {
        Time = new FakeTimeProvider(Start);
        Store = new InMemoryBackupRunStore();
        Lock = new InMemoryBackupLock();
        Coordinator = new TestCoordinator(Lock, Store, Time);
        Configs = new CountingConfigReader(Config());
        Probe = new JobProbe();
        Log = new RecordingLog();
    }

    [TearDown]
    public async Task StopInstances()
    {
        Probe.Gate?.TrySetResult();
        foreach (var instance in _instances)
        {
            await instance.DisposeAsync();
        }
        _instances.Clear();
    }

    protected static BackupConfig Config(
        bool enabled = true,
        string cron = HourlyCron,
        string bucket = "backups",
        string passphrase = "correct horse battery staple",
        int generation = 1,
        DateTimeOffset? updatedAt = null)
    {
        var destination = new BackupDestinationConfig("s3", new S3DestinationConfig("us-east-1", null, bucket, "my-app/", false, null, null));
        return new BackupConfig(enabled, destination, cron, 14, false, passphrase, generation, updatedAt ?? Start);
    }

    protected ScheduleInstance NewInstance()
    {
        var instance = new ScheduleInstance(this);
        _instances.Add(instance);
        return instance;
    }

    // Stops an instance before the test ends, as a restart would.
    protected async Task StopAsync(ScheduleInstance instance)
    {
        _instances.Remove(instance);
        await instance.DisposeAsync();
    }

    // Every row, oldest first, Skipped rows included.
    protected IReadOnlyList<BackupRun> Rows() => [.. Store.Rows.OrderBy(r => r.StartedAt).ThenBy(r => r.ScheduledFor)];

    // Whether the lock can be taken, which it gives back at once.
    protected async Task<bool> LockIsFreeAsync() => !await Lock.IsHeldAsync(CancellationToken.None);
}
