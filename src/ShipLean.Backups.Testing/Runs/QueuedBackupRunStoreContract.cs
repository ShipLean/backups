namespace ShipLean.Backups.Testing.Runs;

// What IQueuedBackupRunStore promises on top of IBackupRunStore.
public abstract class QueuedBackupRunStoreContract : BackupRunStoreContract
{
    [Test]
    public async Task TryAddQueued_WhenNothingIsGoing_ShouldKeepTheRequest()
    {
        var store = await CreateQueuedAsync();
        (await store.NextQueuedAsync(default)).ShouldBeNull();
        var request = BackupRuns.Queued(At(0), RequestedBy);

        var added = await store.TryAddQueuedAsync(request, default);

        added.ShouldBeTrue();
        ShouldBeRow((await store.NextQueuedAsync(default)).ShouldNotBeNull(), request);
        ShouldBeRow(await RowAsync(store, request.Id), request);
        (await store.RunningAsync(default)).ShouldBeEmpty();
    }

    [Test]
    public async Task TryAddQueued_WhenARequestIsWaiting_ShouldRefuse()
    {
        var store = await CreateQueuedAsync();
        var first = await QueueAsync(store);

        var added = await store.TryAddQueuedAsync(BackupRuns.Queued(At(1), RequestedBy), default);

        added.ShouldBeFalse();
        (await CountRowsAsync(store)).ShouldBe(1);
        (await store.NextQueuedAsync(default)).ShouldNotBeNull().Id.ShouldBe(first.Id);
    }

    [Test]
    public async Task TryAddQueued_WhenARunIsGoing_ShouldRefuse()
    {
        var store = await CreateQueuedAsync();
        await store.TryAddRunningAsync(BackupRuns.Running(At(0), RequestedBy), default);

        var added = await store.TryAddQueuedAsync(BackupRuns.Queued(At(1), RequestedBy), default);

        added.ShouldBeFalse();
        (await CountRowsAsync(store)).ShouldBe(1);
        (await store.NextQueuedAsync(default)).ShouldBeNull();
    }

    [Test]
    public async Task TryAddQueued_WhenSomeoneAsked_ShouldKeepWhoUntilItStarts()
    {
        if (RequestedBy is null)
        {
            Assert.Ignore("RequestedBy is overridden with null, so the store's column for who asked is not checked.");
        }

        var store = await CreateQueuedAsync();
        var request = await QueueAsync(store);
        var waiting = await RowAsync(store, request.Id);

        await store.TryStartQueuedAsync(Started(request), default);

        waiting.RequestedBy.ShouldBe(RequestedBy);
        (await RowAsync(store, request.Id)).RequestedBy.ShouldBe(RequestedBy);
    }

    [Test]
    public async Task TryAddQueued_WhenCalledAtOnce_ShouldAddOne()
    {
        var store = await CreateQueuedAsync();
        for (var round = 1; round <= Rounds; round++)
        {
            var added = await AtOnceAsync(store, (other, i) =>
                ((IQueuedBackupRunStore)other).TryAddQueuedAsync(BackupRuns.Queued(At(i), RequestedBy), default));

            added.Count(a => a).ShouldBe(1);
            (await CountRowsAsync(store)).ShouldBe(round);
            var queued = (await store.NextQueuedAsync(default)).ShouldNotBeNull();
            await store.FailQueuedAsync(queued.Id, "next round", At(30), default);
        }
    }

    // The schedule may start a run while a request waits for the worker.
    [Test]
    public async Task TryAddRunning_WhenOnlyARequestIsWaiting_ShouldAdd()
    {
        var store = await CreateQueuedAsync();
        await QueueAsync(store);
        var run = BackupRuns.Scheduled(At(1), At(1));

        var refusal = await store.TryAddRunningAsync(run, default);

        refusal.ShouldBeNull();
        (await store.RunningAsync(default)).ShouldBe([run.Id]);
    }

    [Test]
    public async Task TryStartQueued_WhenTheRowIsQueued_ShouldTakeTheWorkersValues()
    {
        var store = await CreateQueuedAsync();
        var request = await QueueAsync(store);
        var running = Started(request);

        var started = await store.TryStartQueuedAsync(running, default);

        started.ShouldBeTrue();
        ShouldBeRow(await RowAsync(store, request.Id), running);
        (await store.RunningAsync(default)).ShouldBe([request.Id]);
        (await store.NextQueuedAsync(default)).ShouldBeNull();
        (await CountRowsAsync(store)).ShouldBe(1);
    }

    [Test]
    public async Task TryStartQueued_WhenCalledTwice_ShouldStartOnce()
    {
        var store = await CreateQueuedAsync();
        var request = await QueueAsync(store);
        var first = Started(request);
        (await store.TryStartQueuedAsync(first, default)).ShouldBeTrue();

        var second = await store.TryStartQueuedAsync(first with { StartedAt = At(6), Host = "second-worker" }, default);
        await store.FailAsync(request.Id, "failed", At(7), default);
        var afterItFinished = await store.TryStartQueuedAsync(first with { StartedAt = At(8), Host = "second-worker" }, default);

        second.ShouldBeFalse();
        afterItFinished.ShouldBeFalse();
        ShouldBeRow(await RowAsync(store, request.Id), first with { State = BackupRunState.Failed, Error = "failed", FinishedAt = At(7) });
    }

    [Test]
    public async Task TryStartQueued_WhenCalledAtOnce_ShouldStartOnce()
    {
        var store = await CreateQueuedAsync();
        for (var round = 0; round < Rounds; round++)
        {
            var running = Started(await QueueAsync(store));

            var started = await AtOnceAsync(store, (other, _) => ((IQueuedBackupRunStore)other).TryStartQueuedAsync(running, default));

            started.Count(s => s).ShouldBe(1);
            await store.FailAsync(running.Id, "next round", At(30), default);
        }
    }

    // One worker starts the request while another gives up on it.
    [Test]
    public async Task FailQueued_WhenItRacesAStart_ShouldLetOneWin()
    {
        var store = await CreateQueuedAsync();
        for (var round = 0; round < Rounds; round++)
        {
            var request = await QueueAsync(store);
            var running = Started(request);

            var won = await AtOnceAsync(store, (other, i) => i % 2 == 0
                ? ((IQueuedBackupRunStore)other).TryStartQueuedAsync(running, default)
                : ((IQueuedBackupRunStore)other).FailQueuedAsync(request.Id, $"failed by {i}", At(41 + i), default));

            won.Count(w => w).ShouldBe(1);
            var winner = won.ToList().IndexOf(true);
            var expected = winner % 2 == 0
                ? running
                : request with { State = BackupRunState.Failed, Error = $"failed by {winner}", FinishedAt = At(41 + winner) };
            ShouldBeRow(await RowAsync(store, request.Id), expected);
            await store.FailAsync(request.Id, "next round", At(50), default);
        }
    }

    [Test]
    public async Task TryStartQueued_WhenAnotherRunIsGoing_ShouldLeaveTheRowQueued()
    {
        var store = await CreateQueuedAsync();
        var request = await QueueAsync(store);
        await store.TryAddRunningAsync(BackupRuns.Scheduled(At(1), At(1)), default);

        var started = await store.TryStartQueuedAsync(Started(request), default);

        started.ShouldBeFalse();
        ShouldBeRow((await store.NextQueuedAsync(default)).ShouldNotBeNull(), request);
    }

    [Test]
    public async Task TryStartQueued_WhenThereIsNoSuchRow_ShouldAddNone()
    {
        var store = await CreateQueuedAsync();

        var started = await store.TryStartQueuedAsync(BackupRuns.Running(At(0), RequestedBy), default);

        started.ShouldBeFalse();
        (await CountRowsAsync(store)).ShouldBe(0);
    }

    [Test]
    public async Task FailQueued_WhenTheRowIsQueued_ShouldFailIt()
    {
        var store = await CreateQueuedAsync();
        var request = await QueueAsync(store);

        var failed = await store.FailQueuedAsync(request.Id, "Not configured.", At(3), default);

        failed.ShouldBeTrue();
        ShouldBeRow(await RowAsync(store, request.Id), request with { State = BackupRunState.Failed, Error = "Not configured.", FinishedAt = At(3) });
        (await store.NextQueuedAsync(default)).ShouldBeNull();
        (await store.TryStartQueuedAsync(Started(request), default)).ShouldBeFalse();
        (await store.FailQueuedAsync(request.Id, "again", At(4), default)).ShouldBeFalse();
        (await RowAsync(store, request.Id)).Error.ShouldBe("Not configured.");
    }

    [Test]
    public async Task FailQueued_WhenAnotherWorkerStartedTheRow_ShouldChangeNothing()
    {
        var store = await CreateQueuedAsync();
        var request = await QueueAsync(store);
        await store.TryStartQueuedAsync(Started(request), default);
        var before = await RowAsync(store, request.Id);

        var failed = await store.FailQueuedAsync(request.Id, "Not configured.", At(9), default);

        failed.ShouldBeFalse();
        (await RowAsync(store, request.Id)).ShouldBe(before);
    }

    [Test]
    public async Task Record_WhenTheRowIsStillQueued_ShouldChangeNothing()
    {
        var store = await CreateQueuedAsync();
        var request = await QueueAsync(store);

        (await store.RecordDatabaseAsync(request.Id, "key", 1, default)).ShouldBeFalse();
        (await store.SucceedAsync(request.Id, new BackupOutcome(1, 1, 0), At(1), default)).ShouldBeFalse();
        (await store.FailAsync(request.Id, "late", At(1), default)).ShouldBeFalse();
        (await store.CloseAbandonedAsync([request.Id], "abandoned", At(1), default)).ShouldBe(0);

        ShouldBeRow(await RowAsync(store, request.Id), request);
    }

    private async Task<IQueuedBackupRunStore> CreateQueuedAsync() =>
        (await CreateAsync()).ShouldBeAssignableTo<IQueuedBackupRunStore>().ShouldNotBeNull();

    private async Task<BackupRun> QueueAsync(IQueuedBackupRunStore store)
    {
        var request = BackupRuns.Queued(At(0), RequestedBy);
        (await store.TryAddQueuedAsync(request, default)).ShouldBeTrue();
        return request;
    }

    // The row as the worker starts it, with values of its own.
    private static BackupRun Started(BackupRun request) => request with
    {
        State = BackupRunState.Running, StartedAt = At(5), Host = "worker", PassphraseGeneration = 2, DestinationId = new string('c', 64),
    };
}
