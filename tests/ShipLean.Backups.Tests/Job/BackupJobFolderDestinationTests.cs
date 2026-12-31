using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Job;

// A network drive that isn't mounted leaves an empty folder. Only folder destinations are checked.
public class BackupJobFolderDestinationTests
{
    [Test]
    public async Task Run_WhenTheFolderWasEmptied_ShouldFailAndWriteNothing()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(Config());
        await job.Inner.DeleteAsync(first.DatabaseObjectKey!, CancellationToken.None);

        var second = await job.RunAsync(Config());
        var third = await job.RunAsync(Config());

        second.State.ShouldBe(BackupRunState.Failed);
        second.Error.ShouldNotBeNull().ShouldContain("the drive may not be mounted");
        second.Error.ShouldContain("save the backup settings again");
        third.State.ShouldBe(BackupRunState.Failed);
        job.Destination.Puts.Count.ShouldBe(1);
        (await job.KeysAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Run_WhenTheSettingsAreSavedAgain_ShouldAcceptTheEmptyFolder()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(Config());
        await job.Inner.DeleteAsync(first.DatabaseObjectKey!, CancellationToken.None);

        var second = await job.RunAsync(Config() with { UpdatedAt = job.Clock.GetUtcNow() });

        second.State.ShouldBe(BackupRunState.Succeeded);
    }

    [Test]
    public async Task Run_WhenAnOlderBackupWasRemovedByHand_ShouldRun()
    {
        using var job = new JobHarness();
        await job.RunAsync(Config());
        var newest = await job.RunAsync(Config());
        await job.Inner.DeleteAsync(newest.DatabaseObjectKey!, CancellationToken.None);

        var third = await job.RunAsync(Config());

        third.State.ShouldBe(BackupRunState.Succeeded);
    }

    [Test]
    public async Task Run_WhenManyRunsFailedSinceTheDriveWentAway_ShouldStillNotice()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(Config());
        await job.Inner.DeleteAsync(first.DatabaseObjectKey!, CancellationToken.None);
        for (var run = 0; run < 120; run++)
        {
            await job.RunAsync(Config());
        }

        var last = await job.RunAsync(Config());

        last.State.ShouldBe(BackupRunState.Failed);
        job.Destination.Puts.Count.ShouldBe(1);
    }

    [Test]
    public async Task Run_WhenTheProviderIsAnother_ShouldNotCheck()
    {
        using var job = new JobHarness();
        var first = await job.RunAsync(Config("memory"));
        await job.Inner.DeleteAsync(first.DatabaseObjectKey!, CancellationToken.None);

        var second = await job.RunAsync(Config("memory"));

        second.State.ShouldBe(BackupRunState.Succeeded);
    }

    [Test]
    public async Task Run_WhenARealFolderWasEmptied_ShouldFailAndWriteNothing()
    {
        var folder = Directory.CreateTempSubdirectory("backups-job-destination-");
        try
        {
            using var job = new JobHarness { RealDestinations = true };
            var config = Config() with
            {
                Destination = new BackupDestinationConfig(
                    BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig(folder.FullName)),
            };
            (await job.RunAsync(config)).State.ShouldBe(BackupRunState.Succeeded);
            var second = await job.RunAsync(config with { KeepCount = 1 });
            var kept = Directory.EnumerateFiles(folder.FullName, "*", SearchOption.AllDirectories).ShouldHaveSingleItem();
            Directory.Delete(Path.Combine(folder.FullName, "database"), recursive: true);

            var third = await job.RunAsync(config);

            second.State.ShouldBe(BackupRunState.Succeeded);
            kept.ShouldEndWith(Path.GetFileName(second.DatabaseObjectKey)!);
            third.Error.ShouldNotBeNull().ShouldContain("the drive may not be mounted");
            Directory.EnumerateFileSystemEntries(folder.FullName).ShouldBeEmpty();
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Run_WhenTheDriveGoesAwayDuringTheDump_ShouldFailAndSoShouldTheNext()
    {
        using var job = new JobHarness();
        using var drive = new JobDrive(job);
        var first = await job.RunAsync(drive.Config);
        job.Database.Copy = async (output, token) =>
        {
            await output.WriteAsync(JobDatabase.Content, token);
            if (!drive.IsAway)
            {
                drive.Away();
            }
        };

        var second = await job.RunAsync(drive.Config with { KeepCount = 1 });
        var third = await job.RunAsync(drive.Config with { KeepCount = 1 });

        second.State.ShouldBe(BackupRunState.Failed);
        second.Error.ShouldNotBeNull().ShouldContain("the drive may not be mounted");
        second.DatabaseObjectKey.ShouldBeNull();
        third.Error.ShouldBe(second.Error);
        drive.OnTheLocalDisk().ShouldBeEmpty();
        drive.OnTheDrive().ShouldHaveSingleItem().ShouldEndWith(Path.GetFileName(first.DatabaseObjectKey.ShouldNotBeNull()));
    }

    [Test]
    public async Task Run_WhenTheDriveIsAwayDuringOneUpload_ShouldFailAndKeepTheOldBackup()
    {
        var files = new JobSource(new BackupFileRules(FileCopyMode.OneObjectPerFile), "a");
        using var job = new JobHarness { Files = files };
        using var drive = new JobDrive(job);
        var config = drive.Config with { KeepCount = 1 };
        var first = await job.RunAsync(config);
        job.Destination.Putting = _ => drive.Away();
        job.Destination.Stored = _ => drive.Back();

        var second = await job.RunAsync(config);
        job.Destination.Recover();
        files.Open = _ => null;
        var third = await job.RunAsync(config with { IncludeFiles = true });

        second.State.ShouldBe(BackupRunState.Failed);
        second.Error.ShouldNotBeNull().ShouldStartWith("Checking the stored backup failed: The backup database/");
        second.Error.ShouldEndWith("is no longer at the destination.");
        third.State.ShouldBe(BackupRunState.Failed);
        job.Row(first.Id).PrunedAt.ShouldBeNull();
        drive.OnTheDrive().ShouldContain(path => path.EndsWith(Path.GetFileName(first.DatabaseObjectKey!), StringComparison.Ordinal));
    }

    [Test]
    public async Task Run_WhenTheDriveWasAwayDuringTheFirstUpload_ShouldRunOnceItIsBack()
    {
        using var job = new JobHarness();
        using var drive = new JobDrive(job);
        job.Destination.Putting = _ => drive.Away();
        job.Destination.Stored = _ => drive.Back();
        var first = await job.RunAsync(drive.Config);
        job.Destination.Recover();

        var second = await job.RunAsync(drive.Config);

        first.State.ShouldBe(BackupRunState.Failed);
        second.State.ShouldBe(BackupRunState.Succeeded);
        drive.OnTheDrive().ShouldHaveSingleItem();
    }

    [Test]
    public async Task Run_WhenTheSecondDriveCheckCannotBeMade_ShouldLeaveTheObjectUnrecordedAndLogItsKey()
    {
        using var job = new JobHarness();
        await job.RunAsync(Config());
        job.Destination.Stored = _ => job.Store.ThrowOn(nameof(IBackupRunStore.RecentAsync), new InvalidOperationException("Gone."));

        var second = await job.RunAsync(Config());

        second.State.ShouldBe(BackupRunState.Failed);
        second.DatabaseObjectKey.ShouldBeNull();
        job.Destination.Deletes.ShouldBeEmpty();
        var left = job.Destination.Puts[^1];
        job.Logs.Warnings.ShouldContain(w => w.Contains(left, StringComparison.Ordinal));
    }

    [Test]
    public async Task Run_WhenAnotherDestinationsBackupIsMissing_ShouldNotCareAboutIt()
    {
        using var job = new JobHarness();
        var elsewhere = await job.RunAsync(Config(), destinationId: new string('b', 64));
        await job.Inner.DeleteAsync(elsewhere.DatabaseObjectKey!, CancellationToken.None);

        var run = await job.RunAsync(Config());

        run.State.ShouldBe(BackupRunState.Succeeded);
    }

    // The job never claims the newest backup, but the log is the app's.
    [Test]
    public async Task Run_WhenTheOnlyMissingBackupWasPruned_ShouldRun()
    {
        using var job = new JobHarness();
        var pruned = BackupRuns.Running(job.Clock.GetUtcNow()) with { PrunedAt = job.Clock.GetUtcNow() };
        (await job.Store.TryAddRunningAsync(pruned, CancellationToken.None)).ShouldBeNull();
        (await job.Store.RecordDatabaseAsync(pruned.Id, "p/database/gone", 1, CancellationToken.None)).ShouldBeTrue();
        (await job.Store.SucceedAsync(pruned.Id, new BackupOutcome(0, 0, 0), job.Clock.GetUtcNow(), CancellationToken.None)).ShouldBeTrue();
        job.Clock.Advance(TimeSpan.FromMinutes(1));

        var run = await job.RunAsync(Config());

        run.State.ShouldBe(BackupRunState.Succeeded);
    }

    private static BackupConfig Config(string provider = BackupDestinationConfig.FolderProvider) => JobHarness.Config(provider: provider);
}
