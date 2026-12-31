using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Doubles.Copying;

public class InMemoryBackupDestinationTests
{
    [TestCase(BackupProbeResult.WriteStep)]
    [TestCase(BackupProbeResult.ReadStep)]
    [TestCase(BackupProbeResult.DeleteStep)]
    public async Task InMemoryDestination_WhenAStepIsMadeToFail_ShouldThrowDestinationException(string step)
    {
        var destination = new InMemoryBackupDestination();
        destination.Fail(step);

        await Should.ThrowAsync<BackupDestinationException>(() => CallAsync(destination, step));
        var probe = await destination.ProbeAsync(CancellationToken.None);

        probe.Step.ShouldBe(step);
    }

    [Test]
    public async Task StopFailing_WhenTheStepFailed_ShouldWorkAgain()
    {
        var destination = new InMemoryBackupDestination();
        destination.Fail(BackupProbeResult.DeleteStep);

        destination.StopFailing(BackupProbeResult.DeleteStep);

        await Should.NotThrowAsync(() => destination.DeleteAsync("a", CancellationToken.None));
    }

    [Test]
    public async Task Probe_WhenTheReadStepFails_ShouldLeaveNoTestObject()
    {
        var destination = new InMemoryBackupDestination();
        await destination.PutAsync("kept", new MemoryStream([1]), CancellationToken.None);
        destination.Fail(BackupProbeResult.ReadStep);

        await destination.ProbeAsync(CancellationToken.None);

        destination.StopFailing(BackupProbeResult.ReadStep);
        var keys = new List<string>();
        await foreach (var item in destination.ListAsync("", CancellationToken.None))
        {
            keys.Add(item.Key);
        }

        keys.ShouldBe(["kept"]);
    }

    [Test]
    public void Fail_WhenTheStepIsUnknown_ShouldThrow()
    {
        var destination = new InMemoryBackupDestination();

        Should.Throw<ArgumentOutOfRangeException>(() => destination.Fail("list"));
    }

    [Test]
    public void StopFailing_WhenTheStepIsUnknown_ShouldThrow()
    {
        var destination = new InMemoryBackupDestination();

        Should.Throw<ArgumentOutOfRangeException>(() => destination.StopFailing("list"));
    }

    // The call that the step stands for.
    private static Task CallAsync(InMemoryBackupDestination destination, string step) => step switch
    {
        BackupProbeResult.WriteStep => destination.PutAsync("a", new MemoryStream([1]), CancellationToken.None),
        BackupProbeResult.ReadStep => destination.ExistsAsync("a", CancellationToken.None),
        _ => destination.DeleteAsync("a", CancellationToken.None),
    };
}
