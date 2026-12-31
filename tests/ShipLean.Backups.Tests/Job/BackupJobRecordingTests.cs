using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Job;

// The row and the object: a kill or a failure between any two steps leaves what the next run can handle.
public class BackupJobRecordingTests
{
    private static readonly BackupFileRules OneByOne = new(FileCopyMode.OneObjectPerFile, removeUnusedGenerations: true);

    [Test]
    public async Task Run_WhenRecordingTheObjectThrows_ShouldLeaveItAndLogItsKey()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config());
        job.Store.ThrowOn(nameof(IBackupRunStore.RecordDatabaseAsync), new InvalidOperationException("Password=hunter2"));

        var second = await job.RunAsync(JobHarness.Config(keep: 1));

        second.State.ShouldBe(BackupRunState.Failed);
        second.Error.ShouldBe("Recording the run failed (InvalidOperationException).");
        var left = (await job.KeysAsync()).Where(k => k != first.DatabaseObjectKey).ShouldHaveSingleItem();
        job.Destination.Deletes.ShouldBeEmpty();
        job.Logs.Warnings.ShouldContain(w => w.Contains(left, StringComparison.Ordinal));
        job.Logs.All.ShouldNotContain("hunter2");
    }

    [Test]
    public async Task Run_WhenTheRunWasClosedByAnother_ShouldDeleteItsObject()
    {
        var files = new InMemoryBackupFiles(OneByOne);
        await files.PutAsync("a", new MemoryStream([1]), "text/plain", CancellationToken.None);
        using var job = new JobHarness { Files = files };
        var first = await job.RunAsync(JobHarness.Config());
        // Another instance takes over while the object is uploaded: the lock is gone and the row is closed.
        job.Destination.Stored = _ =>
        {
            var running = job.Store.Rows.Where(r => r.State == BackupRunState.Running).Select(r => r.Id).ToList();
            job.Lock.Lose();
            job.Store.CloseAbandonedAsync(running, "closed by another", job.Clock.GetUtcNow(), CancellationToken.None).IsCompletedSuccessfully.ShouldBeTrue();
        };

        // The object is up when the other instance takes over.
        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true));

        second.Error.ShouldBe("closed by another");
        second.DatabaseObjectKey.ShouldBeNull();
        job.Destination.Deletes.ShouldBe([job.Destination.Puts[^1]]);
        (await job.KeysAsync()).ShouldBe([first.DatabaseObjectKey!]);
        job.Row(first.Id).PrunedAt.ShouldBeNull();
        job.Observer.Finished[^1].Succeeded.ShouldBeFalse();
    }

    [Test]
    public async Task Run_WhenTheRunIsClosedWhileFilesAreCopied_ShouldDeleteNothing()
    {
        var files = new InMemoryBackupFiles(OneByOne);
        await files.PutAsync("a", new MemoryStream([1]), "text/plain", CancellationToken.None);
        using var job = new JobHarness { Files = files };
        var first = await job.RunAsync(JobHarness.Config(files: true));
        job.Destination.Putting = key =>
        {
            if (key.Contains("attachments", StringComparison.Ordinal))
            {
                var running = job.Store.Rows.Where(r => r.State == BackupRunState.Running).Select(r => r.Id).ToList();
                job.Store.CloseAbandonedAsync(running, "closed by another", job.Clock.GetUtcNow(), CancellationToken.None).IsCompletedSuccessfully.ShouldBeTrue();
            }
        };

        var second = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        second.Error.ShouldBe("closed by another");
        job.Destination.Deletes.ShouldBeEmpty();
        job.Row(first.Id).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task Run_WhenTheLockIsLostAfterTheUpload_ShouldStillRecordTheObjectAndDeleteNothing()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config());
        var lost = false;
        job.Destination.Stored = _ =>
        {
            lost = true;
            job.Lock.Lose();
        };
        job.Store.ThrowOn(nameof(IBackupRunStore.SucceedAsync), new InvalidOperationException("Must not be reached."));

        var second = await job.RunAsync(JobHarness.Config(keep: 1));

        lost.ShouldBeTrue();
        second.DatabaseObjectKey.ShouldNotBeNull();
        second.State.ShouldBe(BackupRunState.Failed);
        job.Row(first.Id).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task Run_WhenRecordingTheSuccessThrows_ShouldFailAndStillPrune()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config());
        var second = await job.RunAsync(JobHarness.Config());
        job.Store.ThrowOn(nameof(IBackupRunStore.SucceedAsync), new InvalidOperationException("The store is gone."));

        var third = await job.RunAsync(JobHarness.Config(keep: 1));

        third.State.ShouldBe(BackupRunState.Failed);
        third.DatabaseObjectKey.ShouldNotBeNull();
        (await job.KeysAsync()).ShouldBe(new[] { second.DatabaseObjectKey!, third.DatabaseObjectKey }, ignoreOrder: true);
        job.Row(first.Id).PrunedAt.ShouldNotBeNull();
    }

    [Test]
    public async Task Run_WhenTheFailureCannotBeRecorded_ShouldDeleteNothing()
    {
        using var job = new JobHarness();
        await job.RunAsync(JobHarness.Config());
        await job.RunAsync(JobHarness.Config());
        job.Store.ThrowOn(nameof(IBackupRunStore.SucceedAsync), new InvalidOperationException("The store is gone."));
        job.Store.ThrowOn(nameof(IBackupRunStore.FailAsync), new InvalidOperationException("The store is gone."));

        var third = await job.RunAsync(JobHarness.Config(keep: 1));

        third.State.ShouldBe(BackupRunState.Running);
        job.Destination.Deletes.ShouldBeEmpty();
    }

    // The second run fails at one step, as a process killed there would, and the third runs with everything back.
    [TestCase("copy")]
    [TestCase("upload")]
    [TestCase(nameof(IBackupRunStore.RecordDatabaseAsync))]
    [TestCase("file upload")]
    [TestCase(nameof(IBackupRunStore.SucceedAsync))]
    [TestCase("list")]
    [TestCase(nameof(IBackupRunStore.ClaimPruneAsync))]
    [TestCase("delete")]
    public async Task Run_WhenAStepFails_ShouldLeaveWhatTheNextRunCanHandle(string step)
    {
        var files = new InMemoryBackupFiles(OneByOne);
        await files.PutAsync("a", new MemoryStream([1]), "text/plain", CancellationToken.None);
        using var job = new JobHarness { Files = files };
        await job.RunAsync(JobHarness.Config(keep: 1, files: true));
        var gone = new InvalidOperationException("Gone.");
        var reached = false;
        void Break()
        {
            reached = true;
            throw gone;
        }

        switch (step)
        {
            case "copy":
                job.Database.Copy = (_, _) =>
                {
                    Break();
                    return Task.CompletedTask;
                };
                break;
            case "upload":
                job.Destination.Putting = _ => Break();
                break;
            case "file upload":
                job.Destination.Putting = key =>
                {
                    if (key.Contains("attachments", StringComparison.Ordinal))
                    {
                        Break();
                    }
                };
                break;
            case "list":
                job.Destination.Listing = key =>
                {
                    if (key.EndsWith("database/", StringComparison.Ordinal))
                    {
                        Break();
                    }
                };
                break;
            case "delete":
                job.Destination.Deleting = _ => Break();
                break;
            default:
                reached = true;
                job.Store.ThrowOn(step, gone);
                break;
        }

        await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));
        await AssertRestorableAsync(job);
        job.Destination.Recover();
        job.Database.Recover();
        job.Store.Recover(step);

        var last = await job.RunAsync(JobHarness.Config(keep: 1, files: true, generation: 2));

        reached.ShouldBeTrue();
        last.State.ShouldBe(BackupRunState.Succeeded);
        await AssertRestorableAsync(job);
        job.Temp.GetFiles().ShouldBeEmpty();
    }

    // Every backup the log still offers is there, with the files of its passphrase, and there is at least one complete one.
    private static async Task AssertRestorableAsync(JobHarness job)
    {
        var keys = await job.KeysAsync();
        var offered = job.Store.Rows.Where(r => r.State == BackupRunState.Succeeded && r.PrunedAt is null).ToList();
        offered.ShouldNotBeEmpty();
        foreach (var row in offered)
        {
            keys.ShouldContain(row.DatabaseObjectKey!);
            keys.ShouldContain($"p/attachments/g{row.PassphraseGeneration}/a.slbk");
        }
    }
}
