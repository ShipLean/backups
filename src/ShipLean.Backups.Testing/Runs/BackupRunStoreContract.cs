namespace ShipLean.Backups.Testing.Runs;

// What IBackupRunStore promises. Derive from this in your test project and give it your store over your own tables.
// Times are UTC and whole seconds, so any timestamp column keeps them.
public abstract class BackupRunStoreContract
{
    protected static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    // How often a race is run: one try can miss a store that breaks only when two calls overlap.
    protected const int Rounds = 5;

    private static readonly string Destination = BackupRuns.DestinationId;
    private static readonly string OtherDestination = new('b', 64);

    // Who asked for a run. Override it when your table has a foreign key on the column.
    protected virtual string? RequestedBy => "someone";

    // False for a store with no column for FilesMissing: it then reads back as 0.
    protected virtual bool KeepsFilesMissing => true;

    // An empty store. A test may call it more than once, and each call starts empty.
    protected abstract Task<IBackupRunStore> CreateAsync();

    // How many rows the store's table holds, Skipped ones included.
    protected abstract Task<int> CountRowsAsync(IBackupRunStore store);

    // A second store over the same rows, as another process has. Override it when one instance can't be used concurrently.
    protected virtual Task<IBackupRunStore> OpenAnotherAsync(IBackupRunStore store) => Task.FromResult(store);

    [Test]
    public async Task TryAddRunning_WhenNothingIsRunning_ShouldKeepEveryValue()
    {
        var store = await CreateAsync();
        var manual = BackupRuns.Running(Start, RequestedBy) with { PassphraseGeneration = 7 };
        var scheduled = BackupRuns.Scheduled(At(-60), At(1));

        (await store.TryAddRunningAsync(manual, default)).ShouldBeNull();
        ShouldBeRow(await RowAsync(store, manual.Id), manual);
        await store.FailAsync(manual.Id, "stopped", At(1), default);
        (await store.TryAddRunningAsync(scheduled, default)).ShouldBeNull();

        ShouldBeRow(await RowAsync(store, scheduled.Id), scheduled);
    }

    [Test]
    public async Task TryAddRunning_WhenAnotherRowIsRunning_ShouldRefuseBusy()
    {
        var store = await CreateAsync();
        var first = await AddRunningAsync(store, 0);

        var manual = await store.TryAddRunningAsync(BackupRuns.Running(At(1), RequestedBy), default);
        var scheduled = await store.TryAddRunningAsync(BackupRuns.Scheduled(At(1), At(1)), default);

        manual.ShouldBe(BackupRefusal.Busy);
        scheduled.ShouldBe(BackupRefusal.Busy);
        (await CountRowsAsync(store)).ShouldBe(1);
        (await store.RunningAsync(default)).ShouldBe([first.Id]);
    }

    [TestCase(BackupRunState.Succeeded)]
    [TestCase(BackupRunState.Failed)]
    [TestCase(BackupRunState.Skipped)]
    public async Task TryAddRunning_WhenTheOccurrenceHasARow_ShouldRefuseOccurrenceTaken(BackupRunState existing)
    {
        var store = await CreateAsync();
        var occurrence = At(-60);
        if (existing == BackupRunState.Skipped)
        {
            await store.RecordSkippedAsync(BackupRuns.Skipped(occurrence, Start), default);
        }
        else
        {
            var run = BackupRuns.Scheduled(occurrence, Start);
            await store.TryAddRunningAsync(run, default);
            await FinishAsync(store, run.Id, existing);
        }

        var refusal = await store.TryAddRunningAsync(BackupRuns.Scheduled(occurrence, At(1)), default);

        refusal.ShouldBe(BackupRefusal.OccurrenceTaken);
        (await CountRowsAsync(store)).ShouldBe(1);
        (await store.TryAddRunningAsync(BackupRuns.Scheduled(occurrence.AddDays(1), At(2)), default)).ShouldBeNull();
    }

    [Test]
    public async Task TryAddRunning_WhenTheOccurrenceIsTakenAndARunIsGoing_ShouldRefuseOccurrenceTaken()
    {
        var store = await CreateAsync();
        await store.RecordSkippedAsync(BackupRuns.Skipped(At(-60), At(-59)), default);
        (await store.TryAddRunningAsync(BackupRuns.Scheduled(At(-30), At(0)), default)).ShouldBeNull();

        var skipped = await store.TryAddRunningAsync(BackupRuns.Scheduled(At(-60), At(1)), default);
        var running = await store.TryAddRunningAsync(BackupRuns.Scheduled(At(-30), At(1)), default);

        skipped.ShouldBe(BackupRefusal.OccurrenceTaken);
        running.ShouldBe(BackupRefusal.OccurrenceTaken);
        (await CountRowsAsync(store)).ShouldBe(2);
    }

    [Test]
    public async Task TryAddRunning_WhenSomeoneAsked_ShouldKeepWho()
    {
        if (RequestedBy is null)
        {
            Assert.Ignore("RequestedBy is overridden with null, so the store's column for who asked is not checked.");
        }

        var store = await CreateAsync();
        var run = BackupRuns.Running(Start, RequestedBy);

        await store.TryAddRunningAsync(run, default);

        (await RowAsync(store, run.Id)).RequestedBy.ShouldBe(RequestedBy);
    }

    [Test]
    public async Task TryAddRunning_WhenCalledAtOnce_ShouldAddOne()
    {
        var store = await CreateAsync();
        for (var round = 1; round <= Rounds; round++)
        {
            var refusals = await AtOnceAsync(store, (other, i) => other.TryAddRunningAsync(BackupRuns.Running(At(i), RequestedBy), default));

            refusals.Count(r => r is null).ShouldBe(1);
            refusals.Where(r => r is not null).ShouldAllBe(r => r == BackupRefusal.Busy);
            (await CountRowsAsync(store)).ShouldBe(round);
            await store.CloseAbandonedAsync(await store.RunningAsync(default), "next round", At(30), default);
        }
    }

    [Test]
    public async Task Running_WhenRowsAreFinished_ShouldListOnlyTheRunningOne()
    {
        var store = await CreateAsync();
        (await store.RunningAsync(default)).ShouldBeEmpty();
        await AddFinishedAsync(store, 0, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 1, BackupRunState.Failed);
        await store.RecordSkippedAsync(BackupRuns.Skipped(At(2), At(2)), default);
        var running = await AddRunningAsync(store, 3);

        var ids = await store.RunningAsync(default);

        ids.ShouldBe([running.Id]);
    }

    [Test]
    public async Task CloseAbandoned_WhenTheRowIsRunning_ShouldFailIt()
    {
        var store = await CreateAsync();
        var run = await AddRunningAsync(store, 0);
        await store.RecordDatabaseAsync(run.Id, "key", 5, default);

        var closed = await store.CloseAbandonedAsync([run.Id], "abandoned", At(9), default);

        closed.ShouldBe(1);
        ShouldBeRow(await RowAsync(store, run.Id), run with
        {
            State = BackupRunState.Failed, Error = "abandoned", FinishedAt = At(9), DatabaseObjectKey = "key", DatabaseBytes = 5,
        });
    }

    // The ids were read before the lock was taken: rows finished since, or started since, must stay as they are.
    [Test]
    public async Task CloseAbandoned_WhenTheRowsChangedSinceTheyWereRead_ShouldCloseNone()
    {
        var store = await CreateAsync();
        var succeeded = await AddFinishedAsync(store, 0, BackupRunState.Succeeded);
        var failed = await AddFinishedAsync(store, 1, BackupRunState.Failed);
        var later = await AddRunningAsync(store, 2);
        var before = await store.RecentAsync(10, default);

        var closed = await store.CloseAbandonedAsync([succeeded, failed, Guid.NewGuid()], "abandoned", At(9), default);
        var none = await store.CloseAbandonedAsync([], "abandoned", At(9), default);

        closed.ShouldBe(0);
        none.ShouldBe(0);
        (await store.RecentAsync(10, default)).ShouldBe(before);
        (await store.RunningAsync(default)).ShouldBe([later.Id]);
    }

    [Test]
    public async Task RecordDatabase_WhenTheRowIsRunning_ShouldOnlyRecordTheObject()
    {
        var store = await CreateAsync();
        var earlier = await AddFinishedAsync(store, 0, BackupRunState.Failed);
        var untouched = await RowAsync(store, earlier);
        var run = await AddRunningAsync(store, 1);

        var recorded = await store.RecordDatabaseAsync(run.Id, "prefix/database/one", 5_000_000_000, default);

        recorded.ShouldBeTrue();
        ShouldBeRow(await RowAsync(store, run.Id), run with { DatabaseObjectKey = "prefix/database/one", DatabaseBytes = 5_000_000_000 });
        (await RowAsync(store, earlier)).ShouldBe(untouched);
    }

    [Test]
    public async Task Succeed_WhenTheRowIsRunning_ShouldRecordTheOutcome()
    {
        var store = await CreateAsync();
        var run = await AddRunningAsync(store, 0);
        await store.RecordDatabaseAsync(run.Id, "key", 5, default);

        var succeeded = await store.SucceedAsync(run.Id, new BackupOutcome(12, 5_000_000_000, 3), At(9), default);

        succeeded.ShouldBeTrue();
        var row = await RowAsync(store, run.Id);
        row.FilesMissing.ShouldBe(KeepsFilesMissing ? 3 : 0);
        ShouldBeRow(row, run with
        {
            State = BackupRunState.Succeeded, FinishedAt = At(9), DatabaseObjectKey = "key", DatabaseBytes = 5,
            FilesCopied = 12, FilesBytes = 5_000_000_000, FilesMissing = 3,
        });
    }

    [Test]
    public async Task Fail_WhenTheRowIsRunning_ShouldRecordTheErrorAndKeepTheObject()
    {
        var store = await CreateAsync();
        var run = await AddRunningAsync(store, 0);
        await store.RecordDatabaseAsync(run.Id, "key", 5, default);

        var failed = await store.FailAsync(run.Id, "The bucket refused the upload.", At(9), default);

        failed.ShouldBeTrue();
        ShouldBeRow(await RowAsync(store, run.Id), run with
        {
            State = BackupRunState.Failed, Error = "The bucket refused the upload.", FinishedAt = At(9), DatabaseObjectKey = "key", DatabaseBytes = 5,
        });
    }

    [TestCase(BackupRunState.Succeeded)]
    [TestCase(BackupRunState.Failed)]
    public async Task Record_WhenTheRowIsFinished_ShouldChangeNothing(BackupRunState state)
    {
        var store = await CreateAsync();
        var id = await AddFinishedAsync(store, 0, state);
        var running = await AddRunningAsync(store, 1);

        await ShouldIgnoreLateWritesAsync(store, id);

        (await store.RunningAsync(default)).ShouldBe([running.Id]);
    }

    [Test]
    public async Task Record_WhenTheRunWasClosedByAnother_ShouldChangeNothing()
    {
        var store = await CreateAsync();
        var run = await AddRunningAsync(store, 0);
        await store.CloseAbandonedAsync([run.Id], "abandoned", At(1), default);
        var next = await AddRunningAsync(store, 2);

        await ShouldIgnoreLateWritesAsync(store, run.Id);

        (await store.RunningAsync(default)).ShouldBe([next.Id]);
    }

    // Whatever a store reads first, only the write that finds the row still Running may change it.
    [TestCase(false)]
    [TestCase(true)]
    public async Task Succeed_WhenItRacesAnotherClose_ShouldLetOneWin(bool abandoned)
    {
        var store = await CreateAsync();
        for (var round = 0; round < Rounds; round++)
        {
            var run = await AddRunningAsync(store, round);

            var won = await AtOnceAsync(store, async (other, i) =>
            {
                if (i % 2 == 0)
                {
                    return await other.SucceedAsync(run.Id, new BackupOutcome(i, i, 0), At(41 + i), default);
                }

                return abandoned
                    ? await other.CloseAbandonedAsync([run.Id], $"closed by {i}", At(41 + i), default) == 1
                    : await other.FailAsync(run.Id, $"closed by {i}", At(41 + i), default);
            });

            won.Count(w => w).ShouldBe(1);
            var winner = won.ToList().IndexOf(true);
            var expected = winner % 2 == 0
                ? run with { State = BackupRunState.Succeeded, FilesCopied = winner, FilesBytes = winner, FilesMissing = 0 }
                : run with { State = BackupRunState.Failed, Error = $"closed by {winner}" };
            ShouldBeRow(await RowAsync(store, run.Id), expected with { FinishedAt = At(41 + winner) });
        }
    }

    [Test]
    public async Task Record_WhenThereIsNoSuchRow_ShouldAddNone()
    {
        var store = await CreateAsync();
        var id = Guid.NewGuid();

        (await store.RecordDatabaseAsync(id, "key", 1, default)).ShouldBeFalse();
        (await store.SucceedAsync(id, new BackupOutcome(1, 1, 0), At(1), default)).ShouldBeFalse();
        (await store.FailAsync(id, "late", At(1), default)).ShouldBeFalse();

        (await CountRowsAsync(store)).ShouldBe(0);
    }

    [Test]
    public async Task ClaimPrune_WhenOverKeep_ShouldClaimTheOldestAndKeepEveryRow()
    {
        var store = await CreateAsync();
        var first = await AddFinishedAsync(store, 0, BackupRunState.Succeeded);
        var second = await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        var third = await AddFinishedAsync(store, 2, BackupRunState.Succeeded);
        var fourth = await AddFinishedAsync(store, 3, BackupRunState.Succeeded);
        var before = await RowAsync(store, first);

        var claimed = await store.ClaimPruneAsync(Destination, 2, At(50), default);

        claimed.Select(r => r.Id).ShouldBe([first, second], ignoreOrder: true);
        claimed.Single(r => r.Id == first).ShouldBe(before with { PrunedAt = At(50) });
        (await RowAsync(store, first)).ShouldBe(before with { PrunedAt = At(50) });
        (await RowAsync(store, third)).PrunedAt.ShouldBeNull();
        (await RowAsync(store, fourth)).PrunedAt.ShouldBeNull();
        (await CountRowsAsync(store)).ShouldBe(4);
    }

    [Test]
    public async Task ClaimPrune_WhenAFailedRunHasAnObject_ShouldCountIt()
    {
        var store = await CreateAsync();
        var oldest = await AddFinishedAsync(store, 0, BackupRunState.Succeeded);
        var failed = await AddFinishedAsync(store, 1, BackupRunState.Failed);
        await AddFinishedAsync(store, 2, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 3, BackupRunState.Succeeded);

        var claimed = await store.ClaimPruneAsync(Destination, 2, At(50), default);

        claimed.Select(r => r.Id).ShouldBe([oldest, failed], ignoreOrder: true);
    }

    [Test]
    public async Task ClaimPrune_WhenAFailedRunHasNoObject_ShouldIgnoreIt()
    {
        var store = await CreateAsync();
        var oldFailure = await AddFinishedAsync(store, 0, BackupRunState.Failed, withObject: false);
        var first = await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 2, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 3, BackupRunState.Succeeded);
        var newFailure = await AddFinishedAsync(store, 4, BackupRunState.Failed, withObject: false);

        var claimed = await store.ClaimPruneAsync(Destination, 2, At(50), default);

        claimed.Select(r => r.Id).ShouldBe([first]);
        (await RowAsync(store, oldFailure)).PrunedAt.ShouldBeNull();
        (await RowAsync(store, newFailure)).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task ClaimPrune_WhenOnlyFailedRunsAreNewer_ShouldKeepTheLastSucceeded()
    {
        var store = await CreateAsync();
        var older = await AddFinishedAsync(store, 0, BackupRunState.Succeeded);
        var complete = await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        var failed = new List<Guid>();
        for (var i = 2; i < 7; i++)
        {
            failed.Add(await AddFinishedAsync(store, i, BackupRunState.Failed));
        }

        var claimed = await store.ClaimPruneAsync(Destination, 2, At(50), default);

        claimed.Select(r => r.Id).ShouldBe([older, failed[0], failed[1], failed[2]], ignoreOrder: true);
        (await RowAsync(store, complete)).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task ClaimPrune_WhenAnotherDestinationHasANewerSuccess_ShouldStillKeepThisOnes()
    {
        var store = await CreateAsync();
        var complete = await AddFinishedAsync(store, 0, BackupRunState.Succeeded);
        var failed = await AddFinishedAsync(store, 1, BackupRunState.Failed);
        await AddFinishedAsync(store, 2, BackupRunState.Failed);
        await AddFinishedAsync(store, 3, BackupRunState.Succeeded, destination: OtherDestination);

        var claimed = await store.ClaimPruneAsync(Destination, 1, At(50), default);

        claimed.Select(r => r.Id).ShouldBe([failed]);
        (await RowAsync(store, complete)).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task ClaimPrune_WhenAnotherDestinationHasRows_ShouldNeitherCountNorClaimThem()
    {
        var store = await CreateAsync();
        var otherOld = await AddFinishedAsync(store, 0, BackupRunState.Succeeded, destination: OtherDestination);
        var first = await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 2, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 3, BackupRunState.Succeeded);
        var otherNew = await AddFinishedAsync(store, 4, BackupRunState.Succeeded, destination: OtherDestination);
        await AddFinishedAsync(store, 5, BackupRunState.Succeeded, destination: OtherDestination);

        var claimed = await store.ClaimPruneAsync(Destination, 2, At(50), default);

        claimed.Select(r => r.Id).ShouldBe([first]);
        (await RowAsync(store, otherOld)).PrunedAt.ShouldBeNull();
        (await RowAsync(store, otherNew)).PrunedAt.ShouldBeNull();
    }

    // Newest is by StartedAt, whatever order the rows were added in.
    [Test]
    public async Task ClaimPrune_WhenRowsWereAddedOutOfOrder_ShouldOrderByStartedAt()
    {
        var store = await CreateAsync();
        var newest = await AddFinishedAsync(store, 9, BackupRunState.Succeeded);
        var oldest = await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 5, BackupRunState.Succeeded);

        var claimed = await store.ClaimPruneAsync(Destination, 2, At(50), default);

        claimed.Select(r => r.Id).ShouldBe([oldest]);
        (await RowAsync(store, newest)).PrunedAt.ShouldBeNull();
    }

    // The ids differ only in their last byte, so every way of storing a Guid orders them alike.
    [TestCase(BackupRunState.Succeeded)]
    [TestCase(BackupRunState.Failed)]
    public async Task ClaimPrune_WhenStartedAtIsTheSame_ShouldOrderById(BackupRunState state)
    {
        var store = await CreateAsync();
        var low = new Guid("0195477d-0000-7000-8000-000000000001");
        var middle = new Guid("0195477d-0000-7000-8000-000000000002");
        var high = new Guid("0195477d-0000-7000-8000-000000000003");
        foreach (var id in new[] { high, low, middle })
        {
            await AddFinishedAsync(store, 0, state, id: id);
        }

        var claimed = await store.ClaimPruneAsync(Destination, 1, At(50), default);

        claimed.Select(r => r.Id).ShouldBe([low, middle], ignoreOrder: true);
    }

    [Test]
    public async Task ClaimPrune_WhenARunIsStillRunning_ShouldNeitherCountNorClaimIt()
    {
        var store = await CreateAsync();
        await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 2, BackupRunState.Succeeded);
        var newer = await AddRunningAsync(store, 3);
        await store.RecordDatabaseAsync(newer.Id, "newer", 1, default);

        var keepingTwo = await store.ClaimPruneAsync(Destination, 2, At(50), default);
        await store.CloseAbandonedAsync([newer.Id], "abandoned", At(4), default);
        var older = await AddRunningAsync(store, 0);
        await store.RecordDatabaseAsync(older.Id, "older", 1, default);
        var keepingAll = await store.ClaimPruneAsync(Destination, 3, At(51), default);

        keepingTwo.ShouldBeEmpty();
        keepingAll.ShouldBeEmpty();
        (await RowAsync(store, older.Id)).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task ClaimPrune_WhenCalledAgain_ShouldNotClaimARowTwice()
    {
        var store = await CreateAsync();
        var first = await AddFinishedAsync(store, 0, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        (await store.ClaimPruneAsync(Destination, 1, At(50), default)).Select(r => r.Id).ShouldBe([first]);

        var again = await store.ClaimPruneAsync(Destination, 1, At(51), default);

        again.ShouldBeEmpty();
        (await RowAsync(store, first)).PrunedAt.ShouldBe(At(50));
    }

    // A process that lost the lock prunes after others have added rows.
    [Test]
    public async Task ClaimPrune_WhenItComesLate_ShouldTakeNothingAmongTheNewest()
    {
        var store = await CreateAsync();
        var first = await AddFinishedAsync(store, 0, BackupRunState.Succeeded);
        var second = await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        var third = await AddFinishedAsync(store, 2, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 3, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 4, BackupRunState.Failed);

        var claimed = await store.ClaimPruneAsync(Destination, 3, At(2), default);

        claimed.Select(r => r.Id).ShouldBe([first, second], ignoreOrder: true);
        (await RowAsync(store, third)).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task ClaimPrune_WhenCalledAtOnce_ShouldHandEachRowToOneCaller()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var store = await CreateAsync();
            var old = new List<Guid>();
            for (var i = 0; i < 10; i++)
            {
                old.Add(await AddFinishedAsync(store, i, BackupRunState.Succeeded));
            }

            var claims = await AtOnceAsync(store, (other, _) => other.ClaimPruneAsync(Destination, 1, At(50), default));

            claims.SelectMany(c => c).Select(r => r.Id).ShouldBe(old.Take(9), ignoreOrder: true);
        }
    }

    // A pruned row has no object any more, so it takes no place among the newest, also when keepCount is raised later.
    [Test]
    public async Task ClaimPrune_WhenKeepCountGrowsAfterAPrune_ShouldNotCountPrunedRows()
    {
        var store = await CreateAsync();
        var complete = await AddFinishedAsync(store, 0, BackupRunState.Succeeded);
        for (var i = 1; i < 4; i++)
        {
            await AddFinishedAsync(store, i, BackupRunState.Failed);
        }

        (await store.ClaimPruneAsync(Destination, 1, At(50), default)).Count.ShouldBe(2);
        await AddFinishedAsync(store, 4, BackupRunState.Succeeded);

        var claimed = await store.ClaimPruneAsync(Destination, 3, At(51), default);

        claimed.ShouldBeEmpty();
        (await RowAsync(store, complete)).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task Recent_WhenManyRuns_ShouldReturnTheNewestFirstWithoutSkipped()
    {
        var store = await CreateAsync();
        (await store.RecentAsync(10, default)).ShouldBeEmpty();
        var newest = await AddFinishedAsync(store, 9, BackupRunState.Failed);
        var oldest = await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        var middle = await AddFinishedAsync(store, 5, BackupRunState.Succeeded, destination: OtherDestination);
        await store.RecordSkippedAsync(BackupRuns.Skipped(At(10), At(10)), default);
        var running = await AddRunningAsync(store, 7);

        var all = await store.RecentAsync(10, default);
        var two = await store.RecentAsync(2, default);

        all.Select(r => r.Id).ShouldBe([newest, running.Id, middle, oldest]);
        two.Select(r => r.Id).ShouldBe([newest, running.Id]);
    }

    // The ids differ only in their last byte, so every way of storing a Guid orders them alike.
    [Test]
    public async Task Recent_WhenStartedAtIsTheSame_ShouldOrderById()
    {
        var store = await CreateAsync();
        var low = new Guid("0195477d-0000-7000-8000-000000000001");
        var middle = new Guid("0195477d-0000-7000-8000-000000000002");
        var high = new Guid("0195477d-0000-7000-8000-000000000003");
        foreach (var id in new[] { middle, high, low })
        {
            await AddFinishedAsync(store, 0, BackupRunState.Succeeded, id: id);
        }

        var recent = await store.RecentAsync(10, default);
        var newest = await store.RecentAsync(1, default);
        var last = await store.LastSuccessAsync(default);

        recent.Select(r => r.Id).ShouldBe([high, middle, low]);
        newest.Select(r => r.Id).ShouldBe([high]);
        last.ShouldNotBeNull().Id.ShouldBe(high);
    }

    [Test]
    public async Task LastSuccess_WhenNewerRunsDidNotSucceed_ShouldReturnTheNewestSucceeded()
    {
        var store = await CreateAsync();
        await AddFinishedAsync(store, 0, BackupRunState.Failed);
        (await store.LastSuccessAsync(default)).ShouldBeNull();
        var newest = await AddFinishedAsync(store, 5, BackupRunState.Succeeded, destination: OtherDestination);
        await AddFinishedAsync(store, 1, BackupRunState.Succeeded);
        await AddFinishedAsync(store, 6, BackupRunState.Failed);
        var running = await AddRunningAsync(store, 7);
        await store.RecordDatabaseAsync(running.Id, "key", 1, default);

        var last = await store.LastSuccessAsync(default);

        last.ShouldNotBeNull().ShouldBe(await RowAsync(store, newest));
    }

    [Test]
    public async Task LatestOccurrence_WhenRunsAreScheduled_ShouldReturnTheLatestOfAnyState()
    {
        var store = await CreateAsync();
        await AddFinishedAsync(store, 30, BackupRunState.Succeeded);
        (await store.LatestOccurrenceAsync(default)).ShouldBeNull();
        var failed = BackupRuns.Scheduled(At(20), At(31));
        await store.TryAddRunningAsync(failed, default);
        await FinishAsync(store, failed.Id, BackupRunState.Failed);
        (await store.LatestOccurrenceAsync(default)).ShouldBe(At(20));
        var earlier = BackupRuns.Scheduled(At(10), At(32));
        await store.TryAddRunningAsync(earlier, default);

        var latest = await store.LatestOccurrenceAsync(default);

        latest.ShouldBe(At(20));
    }

    // A skipped occurrence is recorded while another run is still going.
    [Test]
    public async Task RecordSkipped_WhenTheOccurrenceIsNew_ShouldAddTheRow()
    {
        var store = await CreateAsync();
        var running = await AddRunningAsync(store, 0);

        await store.RecordSkippedAsync(BackupRuns.Skipped(At(10), At(11)), default);

        (await CountRowsAsync(store)).ShouldBe(2);
        (await store.LatestOccurrenceAsync(default)).ShouldBe(At(10));
        (await store.RunningAsync(default)).ShouldBe([running.Id]);
        (await store.LastSuccessAsync(default)).ShouldBeNull();
        (await store.RecentAsync(10, default)).Select(r => r.Id).ShouldBe([running.Id]);
    }

    [Test]
    public async Task RecordSkipped_WhenTheOccurrenceHasARow_ShouldDoNothing()
    {
        var store = await CreateAsync();
        var run = BackupRuns.Scheduled(At(0), At(0));
        await store.TryAddRunningAsync(run, default);
        var before = await RowAsync(store, run.Id);

        await store.RecordSkippedAsync(BackupRuns.Skipped(At(0), At(1)), default);
        await store.RecordSkippedAsync(BackupRuns.Skipped(At(5), At(6)), default);
        await store.RecordSkippedAsync(BackupRuns.Skipped(At(5), At(7)), default);

        (await RowAsync(store, run.Id)).ShouldBe(before);
        (await CountRowsAsync(store)).ShouldBe(2);
    }

    // Several instances can find the same occurrence too old to run, and record it together.
    [Test]
    public async Task RecordSkipped_WhenCalledAtOnce_ShouldAddOneRow()
    {
        var store = await CreateAsync();
        for (var round = 1; round <= Rounds; round++)
        {
            var occurrence = At(round);

            await AtOnceAsync(store, async (other, i) =>
            {
                await other.RecordSkippedAsync(BackupRuns.Skipped(occurrence, At(30 + i)), default);
                return i;
            });

            (await CountRowsAsync(store)).ShouldBe(round);
        }
    }

    protected static DateTimeOffset At(int minutes) => Start.AddMinutes(minutes);

    // Makes the call from eight callers at the same moment. Each first reads a few times, so that none is still opening
    // its connection while another has finished.
    protected async Task<IReadOnlyList<T>> AtOnceAsync<T>(IBackupRunStore store, Func<IBackupRunStore, int, Task<T>> call)
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new List<Task>();
        var calls = new List<Task<T>>();
        for (var i = 0; i < 8; i++)
        {
            var other = await OpenAnotherAsync(store);
            var number = i;
            var warm = new TaskCompletionSource();
            ready.Add(warm.Task);
            calls.Add(Task.Run(async () =>
            {
                for (var read = 0; read < 3; read++)
                {
                    await other.RunningAsync(default);
                }

                warm.SetResult();
                await go.Task;
                return await call(other, number);
            }));
        }

        // A caller that fails while warming up ends the wait, and its exception comes out below.
        await Task.WhenAny(Task.WhenAll(ready), Task.WhenAny(calls));
        go.SetResult();
        return await Task.WhenAll(calls);
    }

    // Compares a row read from the store with the expected one, allowing for a store without FilesMissing.
    protected void ShouldBeRow(BackupRun actual, BackupRun expected)
    {
        if (!KeepsFilesMissing)
        {
            (actual, expected) = (actual with { FilesMissing = null }, expected with { FilesMissing = null });
        }

        actual.ShouldBe(expected);
    }

    protected static async Task<BackupRun> RowAsync(IBackupRunStore store, Guid id) =>
        (await store.RecentAsync(100, default)).Single(r => r.Id == id);

    private async Task<BackupRun> AddRunningAsync(IBackupRunStore store, int minutes, string? destination = null, Guid? id = null)
    {
        var run = BackupRuns.Running(At(minutes), RequestedBy);
        run = run with { DestinationId = destination ?? Destination, Id = id ?? run.Id };
        (await store.TryAddRunningAsync(run, default)).ShouldBeNull();
        return run;
    }

    private async Task<Guid> AddFinishedAsync(
        IBackupRunStore store, int minutes, BackupRunState state, bool withObject = true, string? destination = null, Guid? id = null)
    {
        var run = await AddRunningAsync(store, minutes, destination, id);
        if (withObject)
        {
            (await store.RecordDatabaseAsync(run.Id, $"database/{run.Id}", 1, default)).ShouldBeTrue();
        }

        await FinishAsync(store, run.Id, state);
        return run.Id;
    }

    private static async Task FinishAsync(IBackupRunStore store, Guid id, BackupRunState state)
    {
        var finished = state == BackupRunState.Succeeded
            ? await store.SucceedAsync(id, new BackupOutcome(0, 0, 0), At(40), default)
            : await store.FailAsync(id, "failed", At(40), default);
        finished.ShouldBeTrue();
    }

    private static async Task ShouldIgnoreLateWritesAsync(IBackupRunStore store, Guid id)
    {
        var before = await store.RecentAsync(10, default);

        (await store.RecordDatabaseAsync(id, "late", 99, default)).ShouldBeFalse();
        (await store.RecentAsync(10, default)).ShouldBe(before);
        (await store.SucceedAsync(id, new BackupOutcome(9, 9, 9), At(45), default)).ShouldBeFalse();
        (await store.RecentAsync(10, default)).ShouldBe(before);
        (await store.FailAsync(id, "late", At(46), default)).ShouldBeFalse();
        (await store.RecentAsync(10, default)).ShouldBe(before);
    }
}
