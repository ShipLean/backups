using ShipLean.Backups.Testing.Copying;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Job;

// What is deleted, and above all what is not.
public class BackupJobRetentionTests
{
    private static readonly BackupFileRules Removing = new(FileCopyMode.OneObjectPerFile, removeUnusedGenerations: true);
    private static readonly BackupFileRules RemovingLenient =
        new(FileCopyMode.OneObjectPerFile, removeUnusedGenerations: true, unreadable: UnreadableFileRule.CountAndContinue);

    [Test]
    public async Task Run_WhenFilesFailAfterTheUpload_ShouldRecordTheObjectAndPrune()
    {
        var files = await FilesAsync(Removing, "a");
        using var job = new JobHarness { Files = files };
        var first = await job.RunAsync(JobHarness.Config(files: true));
        var second = await job.RunAsync(JobHarness.Config(files: true));
        await FailOnANewFileAsync(files, "b");

        var third = await job.RunAsync(JobHarness.Config(keep: 1, files: true));

        third.State.ShouldBe(BackupRunState.Failed);
        third.Error.ShouldBe("Copying the files failed: File 'b' is listed but can't be read.");
        third.DatabaseObjectKey.ShouldNotBeNull();
        third.DatabaseBytes.GetValueOrDefault().ShouldBePositive();
        (await job.KeysAsync("p/database/")).ShouldBe(new[] { second.DatabaseObjectKey!, third.DatabaseObjectKey }, ignoreOrder: true);
        job.Row(first.Id).PrunedAt.ShouldNotBeNull();
        job.Row(second.Id).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task Run_WhenFilesFailEveryNight_ShouldKeepTheLastCompleteBackup()
    {
        var files = await FilesAsync(Removing, "a");
        using var job = new JobHarness { Files = files };
        var complete = await job.RunAsync(JobHarness.Config(keep: 2, files: true));
        await FailOnANewFileAsync(files, "b");

        for (var night = 0; night < 5; night++)
        {
            (await job.RunAsync(JobHarness.Config(keep: 2, files: true))).State.ShouldBe(BackupRunState.Failed);
        }

        var kept = await job.KeysAsync("p/database/");
        kept.Count.ShouldBe(3);
        kept.ShouldContain(complete.DatabaseObjectKey!);
    }

    [Test]
    public async Task Run_WhenFilesFailRightAfterANewPassphrase_ShouldKeepTheOldBackupAndItsFiles()
    {
        var files = await FilesAsync(Removing, "a");
        using var job = new JobHarness { Files = files };
        var first = await job.RunAsync(JobHarness.Config(keep: 1, files: true));
        files.MakeUnreadable("a");

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        second.State.ShouldBe(BackupRunState.Failed);
        (await job.KeysAsync()).ShouldBe(
            ["p/attachments/g1/a.slbk", first.DatabaseObjectKey!, second.DatabaseObjectKey!], ignoreOrder: true);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Run_WhenAPrunedFileIsStillThere_ShouldKeepItsGeneration(bool stillThere)
    {
        using var job = new JobHarness { Files = await FilesAsync(Removing, "a") };
        var first = await job.RunAsync(JobHarness.Config(keep: 1, files: true));
        job.Destination.Deleting = key =>
        {
            if (stillThere && key == first.DatabaseObjectKey)
            {
                throw new BackupDestinationException("Refused.");
            }
        };

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        second.State.ShouldBe(BackupRunState.Succeeded);
        job.Row(first.Id).PrunedAt.ShouldNotBeNull();
        (await job.KeysAsync("p/attachments/g1/")).Count.ShouldBe(stillThere ? 1 : 0);
        (await job.KeysAsync("p/attachments/g2/")).Count.ShouldBe(1);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Run_WhenAFileWasUnreadable_ShouldRemoveNoGeneration(bool unreadable)
    {
        var files = await FilesAsync(RemovingLenient, "a", "b");
        using var job = new JobHarness { Files = files };
        await job.RunAsync(JobHarness.Config(keep: 1, files: true));
        if (unreadable)
        {
            files.MakeUnreadable("b");
        }

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        second.State.ShouldBe(BackupRunState.Succeeded);
        second.FilesMissing.ShouldBe(unreadable ? 1 : 0);
        (await job.KeysAsync("p/attachments/g1/")).Count.ShouldBe(unreadable ? 2 : 0);
    }

    [Test]
    public async Task Run_WhenFilesAreOff_ShouldRemoveNoGeneration()
    {
        using var job = new JobHarness { Files = await FilesAsync(Removing, "a") };
        await job.RunAsync(JobHarness.Config(keep: 1, files: true));

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: false, generation: 2));

        second.State.ShouldBe(BackupRunState.Succeeded);
        (await job.KeysAsync("p/attachments/")).ShouldBe(["p/attachments/g1/a.slbk"]);
    }

    [Test]
    public async Task Run_WhenANameUnderDatabaseIsNotABackup_ShouldRemoveNoGeneration()
    {
        using var job = new JobHarness { Files = await FilesAsync(Removing, "a") };
        await job.RunAsync(JobHarness.Config(keep: 1, files: true));
        await job.Inner.PutAsync("p/database/by-hand.dump.slbk", new MemoryStream([1]), CancellationToken.None);

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        second.State.ShouldBe(BackupRunState.Succeeded);
        (await job.KeysAsync("p/attachments/g1/")).Count.ShouldBe(1);
        job.Logs.Warnings.ShouldContain(w => w.Contains("p/database/by-hand.dump.slbk", StringComparison.Ordinal));
    }

    [TestCase("hidden")]
    [TestCase("failing")]
    public async Task Run_WhenTheListDoesNotShowTheNewBackup_ShouldDeleteNothing(string how)
    {
        using var job = new JobHarness { Files = await FilesAsync(Removing, "a") };
        var first = await job.RunAsync(JobHarness.Config(keep: 1, files: true));
        job.Destination.Putting = key =>
        {
            if (how == "hidden" && key.StartsWith("p/database/", StringComparison.Ordinal))
            {
                job.Destination.Hidden = listed => listed == key;
            }
        };
        job.Destination.Listing = prefix =>
        {
            if (how == "failing" && prefix == "p/database/")
            {
                throw new BackupDestinationException("The list failed.");
            }
        };

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        second.State.ShouldBe(BackupRunState.Succeeded);
        job.Destination.Deletes.ShouldBeEmpty();
        job.Row(first.Id).PrunedAt.ShouldBeNull();
        job.Logs.Warnings.ShouldContain(w => w.Contains("deleted nothing", StringComparison.Ordinal));
    }

    [Test]
    public async Task Run_WhenTheKeepCountIsBelowOne_ShouldPruneNothingAndSayWhy()
    {
        using var job = new JobHarness { Files = await FilesAsync(Removing, "a") };
        var first = await job.RunAsync(JobHarness.Config(files: true));

        var second = await job.RunAsync(JobHarness.Config(keep: 0, files: true, generation: 2));

        second.State.ShouldBe(BackupRunState.Succeeded);
        job.Destination.Deletes.ShouldBeEmpty();
        job.Row(first.Id).PrunedAt.ShouldBeNull();
        job.Logs.Warnings.ShouldContain(w => w.Contains("must be at least 1", StringComparison.Ordinal));
    }

    [Test]
    public async Task Run_WhenPruneFails_ShouldStaySucceeded()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config());
        job.Store.ThrowOn(nameof(IBackupRunStore.ClaimPruneAsync), new InvalidOperationException("The claim failed."));

        var second = await job.RunAsync(JobHarness.Config(keep: 1));

        second.State.ShouldBe(BackupRunState.Succeeded);
        job.Row(first.Id).PrunedAt.ShouldBeNull();
        (await job.KeysAsync()).Count.ShouldBe(2);
        job.Logs.Warnings.ShouldContain(w => w.Contains("claiming them failed", StringComparison.Ordinal));
    }

    [Test]
    public async Task Run_WhenTheLockIsLostBeforeTheClaim_ShouldDeleteNothing()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config());
        job.Destination.Listing = _ => job.Lock.Lose();

        var second = await job.RunAsync(JobHarness.Config(keep: 1));

        second.State.ShouldBe(BackupRunState.Succeeded);
        job.Row(first.Id).PrunedAt.ShouldBeNull();
        job.Destination.Deletes.ShouldBeEmpty();
    }

    // The list is read before the claim and again before old generations go.
    [TestCase(1)]
    [TestCase(2)]
    public async Task Run_WhenTheLockIsGoneButNotYetNoticed_ShouldNotDeleteWhatNeedsIt(int atList)
    {
        using var job = new JobHarness { Files = await FilesAsync(Removing, "a") };
        var first = await job.RunAsync(JobHarness.Config(keep: 1, files: true));
        SilentlyLostLease? held = null;
        job.Leasing = lease => held = new SilentlyLostLease(lease);
        var lists = 0;
        job.Destination.Listing = prefix =>
        {
            if (prefix == "p/database/" && ++lists == atList)
            {
                held!.Gone = true;
            }
        };

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        second.State.ShouldBe(BackupRunState.Succeeded);
        (job.Row(first.Id).PrunedAt is null).ShouldBe(atList == 1);
        (await job.KeysAsync("p/attachments/g1/")).Count.ShouldBe(1);
    }

    [Test]
    public async Task Run_WhenTheLockIsGoneBeforeTheUpload_ShouldUploadNothing()
    {
        using var job = new JobHarness();
        job.Leasing = lease => new SilentlyLostLease(lease) { Gone = true };

        var run = await job.RunAsync(JobHarness.Config());

        run.Error.ShouldBe("Stopped: the backup lease was lost, so another instance may be running a backup.");
        job.Destination.Puts.ShouldBeEmpty();
    }

    // The check is asked before: anything, the upload, the file copy, recording the success, the claim, each delete and
    // the removal of old generations. A database that fails there throws its own exception.
    [TestCase(1, 0, false, false, 0)]
    [TestCase(2, 0, false, false, 0)]
    [TestCase(3, 1, false, false, 0)]
    [TestCase(4, 2, false, false, 0)]
    [TestCase(5, 2, true, false, 0)]
    [TestCase(6, 2, true, true, 0)]
    [TestCase(7, 2, true, true, 1)]
    public async Task Run_WhenTheLockCannotBeConfirmed_ShouldDoNothingMore(int from, int puts, bool succeeded, bool claimed, int deletes)
    {
        using var job = new JobHarness { Files = await FilesAsync(Removing, "a") };
        var first = await job.RunAsync(JobHarness.Config(keep: 1, files: true));
        var before = job.Destination.Puts.Count;
        job.Leasing = lease => new SilentlyLostLease(lease) { GoneFrom = from, Error = new IOException("Password=hunter2") };

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        (job.Destination.Puts.Count - before).ShouldBe(puts);
        second.State.ShouldBe(succeeded ? BackupRunState.Succeeded : BackupRunState.Failed);
        second.Error.ShouldBe(succeeded ? null : "Stopped: the backup lease was lost, so another instance may be running a backup.");
        (job.Row(first.Id).PrunedAt is not null).ShouldBe(claimed);
        job.Destination.Deletes.Count.ShouldBe(deletes);
        (await job.KeysAsync("p/attachments/g1/")).Count.ShouldBe(1);
        job.Logs.All.ShouldNotContain("hunter2");
    }

    // The claim keeps the newest complete run, which is no help when its object has gone.
    [Test]
    public async Task Run_WhenTheNewestCompleteBackupIsGone_ShouldKeepTheOneThatIsThere()
    {
        var files = await FilesAsync(Removing, "a");
        using var job = new JobHarness { Files = files };
        var first = await job.RunAsync(JobHarness.Config(keep: 2, files: true));
        var second = await job.RunAsync(JobHarness.Config(keep: 2, files: true));
        await job.Inner.DeleteAsync(second.DatabaseObjectKey!, CancellationToken.None);
        await FailOnANewFileAsync(files, "b");

        var third = await job.RunAsync(JobHarness.Config(keep: 1, files: true));

        third.State.ShouldBe(BackupRunState.Failed);
        job.Destination.Deletes.ShouldBeEmpty();
        job.Row(first.Id).PrunedAt.ShouldBeNull();
        (await job.KeysAsync("p/database/")).ShouldContain(first.DatabaseObjectKey!);
        job.Logs.Warnings.ShouldContain(w => w.Contains(second.DatabaseObjectKey!, StringComparison.Ordinal));
    }

    // A clock that stepped back: the run just made is not the newest, and the one that is has gone.
    [Test]
    public async Task Run_WhenTheNewestCompleteBackupIsGone_ShouldRemoveNoGeneration()
    {
        using var job = new JobHarness { Files = await FilesAsync(Removing, "a") };
        job.Clock.Advance(TimeSpan.FromHours(1));
        var later = await job.RunAsync(JobHarness.Config(files: true));
        await job.Inner.DeleteAsync(later.DatabaseObjectKey!, CancellationToken.None);

        var earlier = await job.RunAsync(JobHarness.Config(files: true, generation: 2), startedAt: JobHarness.Start);

        earlier.State.ShouldBe(BackupRunState.Succeeded);
        (await job.KeysAsync("p/attachments/g1/")).Count.ShouldBe(1);
    }

    [Test]
    public async Task Run_WhenAnotherDestinationsNewestBackupIsNotHere_ShouldStillPrune()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config());
        await job.RunAsync(JobHarness.Config());
        await job.RunAsync(JobHarness.Config(prefix: "elsewhere/"), destinationId: new string('b', 64));
        // The run that prunes must not be a success here, or it would be the newest one itself.
        job.Store.ThrowOn(nameof(IBackupRunStore.SucceedAsync), new InvalidOperationException("The store is gone."));

        await job.RunAsync(JobHarness.Config(keep: 1));

        job.Row(first.Id).PrunedAt.ShouldNotBeNull();
    }

    [TestCase("gone")]
    [TestCase("unreadable")]
    public async Task Run_WhenTheNewBackupIsNotThereBeforeTheSuccess_ShouldFail(string how)
    {
        using var job = new JobHarness { Files = await FilesAsync(Removing, "a") };
        var first = await job.RunAsync(JobHarness.Config(keep: 1, files: true));
        job.Destination.Stored = key =>
        {
            if (!key.Contains("attachments", StringComparison.Ordinal))
            {
                return;
            }

            if (how == "gone")
            {
                job.Inner.DeleteAsync(job.Destination.Puts[^2], CancellationToken.None).IsCompletedSuccessfully.ShouldBeTrue();
            }
            else
            {
                job.Inner.Fail(BackupProbeResult.ReadStep);
            }
        };

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        second.State.ShouldBe(BackupRunState.Failed);
        second.Error.ShouldNotBeNull().ShouldStartWith("Checking the stored backup failed: ");
        job.Destination.Deletes.ShouldBeEmpty();
        job.Row(first.Id).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task Run_WhenDeletingStopsForALostLock_ShouldNameTheBackupsLeft()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config());
        var second = await job.RunAsync(JobHarness.Config());
        // Asked at the start, before the upload, the success, the claim and each delete: the second delete is refused.
        job.Leasing = lease => new SilentlyLostLease(lease) { GoneFrom = 6 };

        await job.RunAsync(JobHarness.Config(keep: 1));

        var left = job.Logs.Warnings.Single(w => w.Contains("delete these by hand", StringComparison.Ordinal));
        job.Destination.Deletes.ShouldBe([second.DatabaseObjectKey!]);
        left.ShouldContain(first.DatabaseObjectKey!);
        left.ShouldNotContain(second.DatabaseObjectKey!);
    }

    [Test]
    public async Task Run_WhenOtherDestinationHasRuns_ShouldNotTouchThem()
    {
        using var job = new JobHarness();
        var other = new string('b', 64);
        var elsewhere = await job.RunAsync(JobHarness.Config(prefix: "elsewhere/"), destinationId: other);
        await job.RunAsync(JobHarness.Config());

        var last = await job.RunAsync(JobHarness.Config(keep: 1));

        (await job.KeysAsync()).ShouldBe([elsewhere.DatabaseObjectKey!, last.DatabaseObjectKey!], ignoreOrder: true);
        job.Row(elsewhere.Id).PrunedAt.ShouldBeNull();
    }

    // A clock that stepped back sorts the new backup as the oldest.
    [Test]
    public async Task Run_WhenTheClockSteppedBack_ShouldNotDeleteWhatItJustWrote()
    {
        using var job = new JobHarness();
        job.Clock.Advance(TimeSpan.FromHours(1));
        var later = await job.RunAsync(JobHarness.Config());
        job.Store.ThrowOn(nameof(IBackupRunStore.SucceedAsync), new InvalidOperationException("The store is gone."));

        var earlier = await job.RunAsync(JobHarness.Config(keep: 1), startedAt: JobHarness.Start);

        (await job.KeysAsync()).ShouldBe([later.DatabaseObjectKey!, earlier.DatabaseObjectKey!], ignoreOrder: true);
    }

    [Test]
    public async Task Run_WhenARowNamesSomethingElse_ShouldNotDeleteIt()
    {
        using var job = new JobHarness();
        await job.Inner.PutAsync("p/precious", new MemoryStream([1]), CancellationToken.None);
        var odd = BackupRuns.Running(job.Clock.GetUtcNow());
        (await job.Store.TryAddRunningAsync(odd, CancellationToken.None)).ShouldBeNull();
        (await job.Store.RecordDatabaseAsync(odd.Id, "p/precious", 1, CancellationToken.None)).ShouldBeTrue();
        (await job.Store.FailAsync(odd.Id, "x", job.Clock.GetUtcNow(), CancellationToken.None)).ShouldBeTrue();
        job.Clock.Advance(TimeSpan.FromMinutes(1));

        var run = await job.RunAsync(JobHarness.Config(keep: 1));

        run.State.ShouldBe(BackupRunState.Succeeded);
        job.Row(odd.Id).PrunedAt.ShouldNotBeNull();
        (await job.KeysAsync()).ShouldContain("p/precious");
    }

    private static async Task<InMemoryBackupFiles> FilesAsync(BackupFileRules rules, params string[] keys)
    {
        var files = new InMemoryBackupFiles(rules);
        foreach (var key in keys)
        {
            await files.PutAsync(key, new MemoryStream([1, 2, 3]), "text/plain", CancellationToken.None);
        }

        return files;
    }

    private static async Task FailOnANewFileAsync(InMemoryBackupFiles files, string key)
    {
        await files.PutAsync(key, new MemoryStream([1]), "text/plain", CancellationToken.None);
        files.MakeUnreadable(key);
    }
}
