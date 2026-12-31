namespace ShipLean.Backups.Tests;

// In the root namespace of the tests, so that it runs once, after all of them.
[SetUpFixture]
public class TestServersCleanup
{
    [OneTimeTearDown]
    public Task DropDatabases() => Support.TestServers.DropDatabasesAsync();
}
