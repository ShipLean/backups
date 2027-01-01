using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Doubles.Copying;

public class FakeBackupDatabaseTests
{
    [Test]
    public async Task Copy_WhenGivenBytes_ShouldWriteThemAndLeaveOutputOpen()
    {
        var database = new FakeBackupDatabase([1, 2, 3], "sqlite");
        using var output = new MemoryStream();

        await database.CopyAsync(output, CancellationToken.None);

        database.Extension.ShouldBe("sqlite");
        output.CanWrite.ShouldBeTrue();
        output.ToArray().ShouldBe([1, 2, 3]);
    }

    [TestCase(typeof(DatabaseCopyException))]
    [TestCase(typeof(InvalidOperationException))]
    public async Task Copy_WhenToldToFail_ShouldThrowThatException(Type type)
    {
        var database = new FakeBackupDatabase();
        var error = (Exception)(type == typeof(DatabaseCopyException)
            ? new DatabaseCopyException("No copy.")
            : new InvalidOperationException("Unexpected."));
        database.Fail(error);

        var thrown = await Should.ThrowAsync<Exception>(() => database.CopyAsync(new MemoryStream(), CancellationToken.None));

        thrown.ShouldBeSameAs(error);
    }
}
