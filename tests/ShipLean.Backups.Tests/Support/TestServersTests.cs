using System.Diagnostics;
using Npgsql;

namespace ShipLean.Backups.Tests.Support;

public class TestServersTests
{
    [Test]
    public async Task TestServers_WhenAskedTwice_ShouldGiveSeparateDatabasesAndBuckets()
    {
        var databases = await Task.WhenAll(TestServers.NewDatabaseAsync(), TestServers.NewDatabaseAsync());
        var buckets = await Task.WhenAll(TestServers.NewBucketAsync("a/"), TestServers.NewBucketAsync("a/"));

        databases[0].ShouldNotBe(databases[1]);
        buckets[0].Bucket.ShouldNotBe(buckets[1].Bucket);
        buckets[0].Prefix.ShouldBe("a/");
        (await CurrentDatabaseAsync(databases[0])).ShouldBe(new NpgsqlConnectionStringBuilder(databases[0]).Database);
        using var client = TestServers.CreateClient(buckets[1]);
        (await client.ListBucketsAsync()).Buckets.Select(b => b.BucketName).ShouldContain(buckets[1].Bucket);
    }

    [Test]
    public async Task PgDump_WhenRunThroughTheWrapper_ShouldReportVersion18()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(TestServers.PgToolsPath, "pg_dump"), "--version")
        {
            RedirectStandardOutput = true,
        })!;

        var output = await process.StandardOutput.ReadToEndAsync(limit.Token);
        await process.WaitForExitAsync(limit.Token);

        process.ExitCode.ShouldBe(0);
        output.ShouldStartWith("pg_dump (PostgreSQL) 18.");
    }

    private static async Task<string?> CurrentDatabaseAsync(string connectionString)
    {
        const string SQL = "SELECT current_database()";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(SQL, connection);
        return (string?)await command.ExecuteScalarAsync();
    }
}
