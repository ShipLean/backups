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

    private static BackupConfig Config(string provider = BackupDestinationConfig.FolderProvider) => JobHarness.Config(provider: provider);
}
