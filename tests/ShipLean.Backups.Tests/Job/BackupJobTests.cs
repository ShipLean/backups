using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Testing.Copying;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Job;

// ShipLean's job tests on the doubles, with the outcome, the messages and the observers.
public class BackupJobTests
{
    private static readonly BackupFileRules OneByOne = new(FileCopyMode.OneObjectPerFile);

    [Test]
    public async Task Run_WhenConfigured_ShouldUploadEncryptedDumpAndSucceed()
    {
        using var job = new JobHarness();
        var config = JobHarness.Config(generation: 3);

        var run = await job.RunAsync(config);

        var key = new BackupObjectNames(job.Options).Run("p/", run.StartedAt, run.Id, 3, "dump");
        run.State.ShouldBe(BackupRunState.Succeeded);
        run.DatabaseObjectKey.ShouldBe(key);
        key.ShouldStartWith("p/database/my-app-20261024T140000Z-");
        key.ShouldEndWith("-g3.dump.slbk");
        (await job.KeysAsync()).ShouldBe([key]);
        run.DatabaseBytes.ShouldBe(job.Inner.Read(key).Length);
        run.FilesCopied.ShouldBe(0);
        run.FilesBytes.ShouldBe(0);
        run.Error.ShouldBeNull();
        (await job.DecryptAsync(key, config.Passphrase)).ShouldBe(JobDatabase.Content);
        await Should.ThrowAsync<BackupDecryptException>(() => job.DecryptAsync(key, "wrong passphrase"));
    }

    [Test]
    public async Task Run_WhenFilesOn_ShouldCopyThemAndRecordTheCounts()
    {
        var files = new InMemoryBackupFiles(OneByOne);
        await files.PutAsync("a", new MemoryStream([1, 2, 3]), "text/plain", CancellationToken.None);
        using var job = new JobHarness { Files = files };

        var run = await job.RunAsync(JobHarness.Config(files: true));

        run.State.ShouldBe(BackupRunState.Succeeded);
        run.FilesCopied.ShouldBe(1);
        run.FilesBytes.GetValueOrDefault().ShouldBePositive();
        (await job.KeysAsync("p/attachments/")).ShouldBe(["p/attachments/g1/a.slbk"]);
    }

    [Test]
    public async Task Run_WhenFilesOff_ShouldCopyNone()
    {
        var files = new InMemoryBackupFiles(OneByOne);
        await files.PutAsync("a", new MemoryStream([1]), "text/plain", CancellationToken.None);
        using var job = new JobHarness { Files = files };

        var run = await job.RunAsync(JobHarness.Config(files: false));

        run.State.ShouldBe(BackupRunState.Succeeded);
        (await job.KeysAsync()).ShouldBe([run.DatabaseObjectKey!]);
    }

    [Test]
    public async Task Run_WhenOverKeepCount_ShouldDeleteOldestAndMarkPruned()
    {
        using var job = new JobHarness();
        var config = JobHarness.Config(keep: 2);
        var first = await job.RunAsync(config);
        var second = await job.RunAsync(config);
        (await job.KeysAsync()).Count.ShouldBe(2);

        var third = await job.RunAsync(config);

        (await job.KeysAsync()).ShouldBe(new[] { second.DatabaseObjectKey!, third.DatabaseObjectKey! }, ignoreOrder: true);
        job.Row(first.Id).PrunedAt.ShouldBe(JobHarness.Start.AddMinutes(2));
        job.Row(first.Id).State.ShouldBe(BackupRunState.Succeeded);
        job.Row(second.Id).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task Run_WhenDeleteFails_ShouldSucceedAndWarnWithKey()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config(keep: 1));
        job.Inner.Fail(BackupProbeResult.DeleteStep);

        var second = await job.RunAsync(JobHarness.Config(keep: 1));

        second.State.ShouldBe(BackupRunState.Succeeded);
        job.Row(first.Id).PrunedAt.ShouldNotBeNull();
        (await job.KeysAsync()).ShouldContain(first.DatabaseObjectKey!);
        job.Logs.Warnings.ShouldContain(w => w.Contains(first.DatabaseObjectKey!, StringComparison.Ordinal));
    }

    [Test]
    public async Task Run_WhenUploadFails_ShouldFailAndNotPrune()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config());
        job.Inner.Fail(BackupProbeResult.WriteStep);

        var second = await job.RunAsync(JobHarness.Config(keep: 1));

        second.State.ShouldBe(BackupRunState.Failed);
        second.Error.ShouldNotBeNull().ShouldStartWith("The upload failed: The in-memory destination was told to fail at write");
        second.DatabaseObjectKey.ShouldBeNull();
        job.Row(first.Id).PrunedAt.ShouldBeNull();
        (await job.KeysAsync()).ShouldBe([first.DatabaseObjectKey!]);
    }

    [Test]
    public async Task Run_WhenDumpFails_ShouldFailWithMessage()
    {
        using var job = new JobHarness();
        job.Database.Copy = (_, _) => throw new DatabaseCopyException("pg_dump exited with code 1: could not connect to the server.");

        var run = await job.RunAsync(JobHarness.Config(files: true));

        run.State.ShouldBe(BackupRunState.Failed);
        run.Error.ShouldBe("The database dump failed: pg_dump exited with code 1: could not connect to the server.");
        run.DatabaseObjectKey.ShouldBeNull();
        (await job.KeysAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Run_WhenUnexpectedError_ShouldKeepItsMessageOutOfTheRowAndTheLogs()
    {
        using var job = new JobHarness();
        job.Database.Copy = (_, _) => throw new InvalidOperationException("Host=db;Password=hunter2");

        var failed = await job.RunAsync(JobHarness.Config());
        job.Database.Recover();
        job.Store.ThrowOn(nameof(IBackupRunStore.ClaimPruneAsync), new InvalidOperationException("Password=hunter2"));
        var succeeded = await job.RunAsync(JobHarness.Config(keep: 1));

        failed.Error.ShouldBe("The database dump failed (InvalidOperationException).");
        succeeded.State.ShouldBe(BackupRunState.Succeeded);
        job.Logs.All.ShouldContain("System.InvalidOperationException");
        job.Logs.All.ShouldContain("claiming them failed");
        job.Logs.All.ShouldNotContain("hunter2");
    }

    [Test]
    public async Task Run_WhenATrustedErrorHasAnInnerOne_ShouldNotLogWhatIsInside()
    {
        using var job = new JobHarness();
        job.Database.Copy = (_, _) => throw new DatabaseCopyException("The copy failed.", new InvalidOperationException("Password=hunter2"));

        var run = await job.RunAsync(JobHarness.Config());

        run.Error.ShouldBe("The database dump failed: The copy failed.");
        job.Logs.All.ShouldContain("DatabaseCopyException: The copy failed.");
        job.Logs.All.ShouldNotContain("hunter2");
    }

    [Test]
    public async Task Run_WhenTempFolderMissing_ShouldFailNamingTempFile()
    {
        using var job = new JobHarness();
        var copies = 0;
        job.Database.Copy = (_, _) =>
        {
            copies++;
            return Task.CompletedTask;
        };
        job.Temp.Delete(recursive: true);

        var run = await job.RunAsync(JobHarness.Config());

        run.State.ShouldBe(BackupRunState.Failed);
        run.Error.ShouldNotBeNull().ShouldStartWith("The temporary file could not be created: ");
        copies.ShouldBe(0);
    }

    [Test]
    public async Task Run_WhenAFileIsUnreadable_ShouldFailNamingItsKey()
    {
        var files = new InMemoryBackupFiles(OneByOne);
        await files.PutAsync("gone", new MemoryStream([1]), "text/plain", CancellationToken.None);
        files.MakeUnreadable("gone");
        using var job = new JobHarness { Files = files };

        var run = await job.RunAsync(JobHarness.Config(files: true));

        run.State.ShouldBe(BackupRunState.Failed);
        run.Error.ShouldBe("Copying the files failed: File 'gone' is listed but can't be read.");
    }

    [TestCase(null)]
    [TestCase("upload")]
    [TestCase("dump")]
    public async Task Run_WhenFinished_ShouldLeaveNoTempFile(string? failAt)
    {
        using var job = new JobHarness();
        var during = -1;
        job.Database.Copy = async (output, token) =>
        {
            await output.WriteAsync(JobDatabase.Content, token);
            during = job.Temp.GetFiles().Length;
            if (failAt == "dump")
            {
                throw new DatabaseCopyException("pg_dump was killed.");
            }
        };
        if (failAt == "upload")
        {
            job.Inner.Fail(BackupProbeResult.WriteStep);
        }

        var run = await job.RunAsync(JobHarness.Config());

        run.State.ShouldBe(failAt is null ? BackupRunState.Succeeded : BackupRunState.Failed);
        during.ShouldBe(1);
        job.Temp.GetFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Run_WhenLeaseLost_ShouldStopAndFail()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(JobHarness.Config());
        job.Database.Copy = (_, token) =>
        {
            job.Lock.Lose();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        var second = await job.RunAsync(JobHarness.Config(keep: 1));

        second.State.ShouldBe(BackupRunState.Failed);
        second.Error.ShouldBe("Stopped: the backup lease was lost, so another instance may be running a backup.");
        (await job.KeysAsync()).ShouldBe([first.DatabaseObjectKey!]);
        job.Row(first.Id).PrunedAt.ShouldBeNull();
    }

    [Test]
    public async Task Run_WhenTheAppShutsDown_ShouldSayItStopped()
    {
        using var job = new JobHarness();
        using var stopping = new CancellationTokenSource();
        job.Database.Copy = async (_, token) =>
        {
            await stopping.CancelAsync();
            token.ThrowIfCancellationRequested();
        };

        var run = await job.RunAsync(JobHarness.Config(), stopping.Token);

        run.State.ShouldBe(BackupRunState.Failed);
        run.Error.ShouldBe("Stopped: My App shut down during the run.");
    }

    [Test]
    public async Task Run_WhenFinished_ShouldTellTheObserversAndGoOnPastOneThatThrows()
    {
        using var job = new JobHarness();
        job.FirstObservers.Add(new ThrowingObserver());
        job.Database.Copy = (_, _) =>
        {
            job.Clock.Advance(TimeSpan.FromSeconds(42));
            return Task.CompletedTask;
        };

        var run = await job.RunAsync(JobHarness.Config(), trigger: BackupTriggerKind.Scheduled);

        run.State.ShouldBe(BackupRunState.Succeeded);
        job.Observer.Finished.ShouldBe(
            [new BackupRunFinished(run.Id, BackupTriggerKind.Scheduled, "s3", true, JobHarness.Start, JobHarness.Start.AddSeconds(42))]);
        job.Logs.Warnings.ShouldContain(w => w.Contains("An observer", StringComparison.Ordinal));
        job.Logs.All.ShouldNotContain("hunter2");
    }

    [Test]
    public async Task Run_WhenItFails_ShouldTellTheObserversSo()
    {
        using var job = new JobHarness();
        job.Inner.Fail(BackupProbeResult.WriteStep);

        var run = await job.RunAsync(JobHarness.Config());

        job.Observer.Finished.Single().Succeeded.ShouldBeFalse();
        job.Observer.Finished.Single().Trigger.ShouldBe(BackupTriggerKind.Manual);
        job.Observer.Finished.Single().RunId.ShouldBe(run.Id);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Run_WhenProductIsShipLean_ShouldCountOnTodaysMeter(bool succeeds)
    {
        using var job = new JobHarness { Options = new BackupsOptions("shiplean", "ShipLean", "SHIPLEAN_BACKUP_") };
        if (!succeeds)
        {
            job.Inner.Fail(BackupProbeResult.WriteStep);
        }

        var meters = job.Services.GetRequiredService<IMeterFactory>();
        var counted = new List<(long Value, object? Outcome)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Scope == meters && instrument.Meter.Name == "ShipLean" && instrument.Name == "shiplean.backup.runs")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => counted.Add((value, tags.ToArray().Single(t => t.Key == "outcome").Value)));
        listener.Start();

        await job.RunAsync(JobHarness.Config());

        counted.ShouldBe([(1L, (object?)(succeeds ? "succeeded" : "failed"))]);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Run_WhenFinished_ShouldDisposeTheDestinationOnce(bool fails)
    {
        using var job = new JobHarness();
        if (fails)
        {
            job.Inner.Fail(BackupProbeResult.WriteStep);
        }

        await job.RunAsync(JobHarness.Config());

        job.Destination.Disposals.ShouldBe(1);
    }

    [Test]
    public async Task Run_WhenStarted_ShouldSweepOldTemporaryFiles()
    {
        using var job = new JobHarness();
        var left = Path.Combine(job.Temp.FullName, $"my-app-backup-{Guid.Empty:N}.tmp");
        await File.WriteAllTextAsync(left, "a plain database");
        File.SetLastWriteTimeUtc(left, JobHarness.Start.AddHours(-25).UtcDateTime);

        await job.RunAsync(JobHarness.Config());

        File.Exists(left).ShouldBeFalse();
    }

    private sealed class ThrowingObserver : IBackupObserver
    {
        public void RunFinished(BackupRunFinished finished) => throw new InvalidOperationException("Password=hunter2");
    }
}
