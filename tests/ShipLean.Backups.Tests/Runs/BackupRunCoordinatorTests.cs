using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ShipLean.Backups.Locking;
using ShipLean.Backups.Runs;
using ShipLean.Backups.Testing.Runs;
using ShipLean.Backups.Tests.Support;

namespace ShipLean.Backups.Tests.Runs;

public class BackupRunCoordinatorTests
{
    private const string Abandoned = "Abandoned: the instance running it stopped.";

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Now);
    private InMemoryBackupRunStore _store = null!;
    private InMemoryBackupLock _lock = null!;

    [SetUp]
    public void CreateStoreAndLock()
    {
        _store = new InMemoryBackupRunStore();
        _lock = new InMemoryBackupLock();
    }

    [Test]
    public async Task Begin_WhenFree_ShouldAddTheRunningRowAndHandOverTheLease()
    {
        var occurrence = Now.AddHours(-10).ToOffset(TimeSpan.FromHours(7));
        var request = new BackupBeginRequest(BackupTriggerKind.Scheduled, "someone", occurrence);

        var result = await Coordinator().BeginAsync(request, Snapshot(), default);

        await using var lease = result.Lease.ShouldNotBeNull();
        result.Refusal.ShouldBeNull();
        var run = result.Run.ShouldNotBeNull();
        _store.Rows.ShouldBe([run]);
        run.ShouldBe(new BackupRun(
            run.Id, BackupTriggerKind.Scheduled, BackupRunState.Running, occurrence, Now, null, "someone", 3, null, null,
            null, null, null, null, null, Dns.GetHostName(), BackupDestinationId.Of(Snapshot().Destination)));
        run.ScheduledFor!.Value.Offset.ShouldBe(TimeSpan.Zero);
        run.Id.Version.ShouldBe(7);
        run.Id.ToString("N")[..12].ShouldBe(Now.ToUnixTimeMilliseconds().ToString("x12", null));
        (await _lock.IsHeldAsync(default)).ShouldBeTrue();
    }

    [Test]
    public async Task Begin_WhenLockHeld_ShouldRefuseBusyAndTouchNoRow()
    {
        var other = BackupRuns.Running(Now.AddMinutes(-5));
        await _store.TryAddRunningAsync(other, default);
        await using var held = await _lock.TryTakeAsync(default);

        var result = await Coordinator().BeginAsync(Manual(), Snapshot(), default);

        result.ShouldBe(new BackupBeginResult(null, null, BackupRefusal.Busy));
        _store.Rows.ShouldBe([other]);
    }

    [Test]
    public async Task Begin_WhenARunWasCutOff_ShouldCloseItFirst()
    {
        var dead = BackupRuns.Running(Now.AddHours(-3));
        await _store.TryAddRunningAsync(dead, default);

        var result = await Coordinator().BeginAsync(Manual(), Snapshot(), default);

        await using var lease = result.Lease.ShouldNotBeNull();
        var run = result.Run.ShouldNotBeNull();
        _store.Rows.ShouldBe(
            [dead with { State = BackupRunState.Failed, Error = Abandoned, FinishedAt = Now }, run], ignoreOrder: true);
    }

    // This process takes the lock and loses it at once; another takes it, closes the dead run and starts its own.
    [Test]
    public async Task Begin_WhenTheLockWasLostBeforeClosing_ShouldLeaveTheNewHoldersRunAlone()
    {
        var dead = BackupRuns.Running(Now.AddHours(-3));
        await _store.TryAddRunningAsync(dead, default);
        BackupBeginResult? newHolder = null;
        var losing = new LockWithAfterTake(_lock, async () =>
        {
            _lock.Lose();
            newHolder = await Coordinator().BeginAsync(Manual(), Snapshot(), default);
        });

        var result = await new BackupRunCoordinator(_store, losing, _clock).BeginAsync(Manual(), Snapshot(), default);

        result.Refusal.ShouldBe(BackupRefusal.Busy);
        var theirs = newHolder.ShouldNotBeNull().Run.ShouldNotBeNull();
        _store.Rows.Single(r => r.Id == theirs.Id).ShouldBe(theirs);
        _store.Rows.Count.ShouldBe(2);
        await using var theirLease = newHolder.Lease.ShouldNotBeNull();
        await theirLease.EnsureHeldAsync(default);
    }

    [Test]
    public async Task Begin_WhenOccurrenceTaken_ShouldRefuseAndFreeTheLock()
    {
        var occurrence = Now.AddHours(-12);
        await _store.RecordSkippedAsync(BackupRuns.Skipped(occurrence, occurrence), default);

        var result = await Coordinator().BeginAsync(
            new BackupBeginRequest(BackupTriggerKind.Scheduled, null, occurrence), Snapshot(), default);

        result.ShouldBe(new BackupBeginResult(null, null, BackupRefusal.OccurrenceTaken));
        (await _lock.IsHeldAsync(default)).ShouldBeFalse();
    }

    [TestCase(nameof(IBackupRunStore.RunningAsync))]
    [TestCase(nameof(IBackupRunStore.CloseAbandonedAsync))]
    [TestCase(nameof(IBackupRunStore.TryAddRunningAsync))]
    public async Task Begin_WhenTheStoreThrows_ShouldFreeTheLock(string method)
    {
        var failure = new InvalidOperationException("The store is away.");
        _store.ThrowOn(method, failure);

        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => Coordinator().BeginAsync(Manual(), Snapshot(), default));

        thrown.ShouldBeSameAs(failure);
        (await _lock.IsHeldAsync(default)).ShouldBeFalse();
    }

    [Test]
    public async Task Begin_WhenARunningRowAppearedAfterTheRead_ShouldRefuseBusy()
    {
        var late = BackupRuns.Running(Now.AddSeconds(-1));
        var appearing = new LockWithAfterTake(_lock, () => _store.TryAddRunningAsync(late, default));

        var result = await new BackupRunCoordinator(_store, appearing, _clock).BeginAsync(Manual(), Snapshot(), default);

        result.ShouldBe(new BackupBeginResult(null, null, BackupRefusal.Busy));
        _store.Rows.ShouldBe([late]);
        (await _lock.IsHeldAsync(default)).ShouldBeFalse();

        var next = await Coordinator().BeginAsync(Manual(), Snapshot(), default);

        await using var lease = next.Lease.ShouldNotBeNull();
        _store.Rows.Single(r => r.Id == late.Id).State.ShouldBe(BackupRunState.Failed);
        next.Run.ShouldNotBeNull().State.ShouldBe(BackupRunState.Running);
    }

    [Test]
    public async Task Begin_WhenQueued_ShouldStartThatRow()
    {
        var queued = BackupRuns.Queued(Now.AddMinutes(-2), "someone") with { Host = "web", PassphraseGeneration = 1 };
        await _store.TryAddQueuedAsync(queued, default);

        var result = await Coordinator().BeginAsync(Queued(queued), Snapshot(), default);

        await using var lease = result.Lease.ShouldNotBeNull();
        var run = queued with
        {
            State = BackupRunState.Running, StartedAt = Now, PassphraseGeneration = 3, Host = Dns.GetHostName(),
            DestinationId = BackupDestinationId.Of(Snapshot().Destination),
        };
        result.Run.ShouldBe(run);
        _store.Rows.ShouldBe([run]);
    }

    [Test]
    public async Task Begin_WhenTheQueuedRowIsNoLongerQueued_ShouldRefuseBusyAndFreeTheLock()
    {
        var queued = BackupRuns.Queued(Now.AddMinutes(-2));
        await _store.TryAddQueuedAsync(queued, default);
        await _store.FailQueuedAsync(queued.Id, "Given up.", Now, default);

        var result = await Coordinator().BeginAsync(Queued(queued), Snapshot(), default);

        result.ShouldBe(new BackupBeginResult(null, null, BackupRefusal.Busy));
        (await _lock.IsHeldAsync(default)).ShouldBeFalse();
    }

    // Two processes on one database: each has its own lock instance, and they share the run log.
    [Test]
    public async Task Begin_WhenTwoProcessesRace_ShouldStartOne()
    {
        var connectionString = await TestServers.NewDatabaseAsync();
        BackupRunCoordinator Process() => new(_store, new PostgresBackupLock(() => connectionString, _clock), _clock);

        for (var round = 0; round < 10; round++)
        {
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = new[] { Process(), Process() }.Select(process => Task.Run(async () =>
            {
                await go.Task;
                return await process.BeginAsync(Manual(), Snapshot(), default);
            })).ToList();

            go.SetResult();
            var results = await Task.WhenAll(starts);

            var winner = results.Where(r => r.Lease is not null).ShouldHaveSingleItem();
            await using var lease = winner.Lease;
            results.Single(r => r.Lease is null).Refusal.ShouldBe(BackupRefusal.Busy);
            // One who comes while it runs sees its row as Running, and must still leave it alone.
            (await Process().BeginAsync(Manual(), Snapshot(), default)).Refusal.ShouldBe(BackupRefusal.Busy);
            var run = winner.Run.ShouldNotBeNull();
            _store.Rows.Where(r => r.State == BackupRunState.Running).ShouldBe([run]);
            (await _store.SucceedAsync(run.Id, new BackupOutcome(0, 0, 0), Now, default)).ShouldBeTrue();
        }
    }

    [Test]
    public void AddBackups_WhenTheAppHasAStoreAndADatabase_ShouldRegisterTheCoordinator()
    {
        var services = new ServiceCollection();

        services.AddSingleton<IBackupRunStore>(_store);
        services.AddBackups(new BackupsOptions("my-app", "My App", "MYAPP_BACKUP_")).UseSqlite(_ => "Data Source=app.db");

        using var provider = (ServiceProvider)new DefaultServiceProviderFactory().CreateServiceProvider(services);
        provider.GetRequiredService<IBackupRunCoordinator>().ShouldBeOfType<BackupRunCoordinator>();
    }

    private static BackupBeginRequest Manual() => new(BackupTriggerKind.Manual, null, null);

    private static BackupBeginRequest Queued(BackupRun queued) => new(queued.Trigger, queued.RequestedBy, null, queued);

    private static BackupConfig Snapshot() => new(
        true, new BackupDestinationConfig(BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig("/backups")),
        "0 2 * * *", 14, true, "a passphrase", 3, Now);

    private BackupRunCoordinator Coordinator() => new(_store, _lock, _clock);

    // Runs something in the gap between taking the lock and what the coordinator does next.
    private sealed class LockWithAfterTake(IBackupLock inner, Func<Task> afterTake) : IBackupLock
    {
        public async Task<IBackupLease?> TryTakeAsync(CancellationToken cancellationToken)
        {
            var lease = await inner.TryTakeAsync(cancellationToken);
            await afterTake();
            return lease;
        }

        public Task<bool> IsHeldAsync(CancellationToken cancellationToken) => inner.IsHeldAsync(cancellationToken);
    }
}
