using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Doubles.Runs;

public class RunDoubleTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Store_WhenToldToThrow_ShouldThrowAndChangeNothingUntilRecovered()
    {
        var store = new InMemoryBackupRunStore();
        var run = BackupRuns.Running(Now);
        store.ThrowOn(nameof(IBackupRunStore.TryAddRunningAsync), new InvalidOperationException("down"));

        await Should.ThrowAsync<InvalidOperationException>(() => store.TryAddRunningAsync(run, default));

        store.Rows.ShouldBeEmpty();
        (await store.RunningAsync(default)).ShouldBeEmpty();
        store.Recover(nameof(IBackupRunStore.TryAddRunningAsync));
        (await store.TryAddRunningAsync(run, default)).ShouldBeNull();
        store.Rows.ShouldBe([run]);
    }

    [Test]
    public async Task ConfigReader_WhenSet_ShouldReturnTheSettings()
    {
        var reader = new SettableBackupConfigReader();
        (await reader.ReadAsync(default)).ShouldBeNull();
        var destination = new BackupDestinationConfig(BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig("/backups"));
        var config = new BackupConfig(true, destination, "0 3 * * *", 7, false, "passphrase", 1, Now);

        reader.Config = config;

        (await reader.ReadAsync(default)).ShouldBe(config);
    }

    [Test]
    public void Observer_WhenRunsFinish_ShouldKeepThemInOrder()
    {
        var observer = new RecordingBackupObserver();
        var first = new BackupRunFinished(Guid.NewGuid(), BackupTriggerKind.Manual, "s3", true, Now, Now);
        var second = first with { RunId = Guid.NewGuid(), Succeeded = false };

        observer.RunFinished(first);
        observer.RunFinished(second);

        observer.Finished.ShouldBe([first, second]);
    }
}
