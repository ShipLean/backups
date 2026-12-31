using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using DotNet.Testcontainers.Builders;
using Npgsql;
using Testcontainers.PostgreSql;

namespace ShipLean.Backups.Tests.Support;

// The Postgres and S3 servers the tests share. BACKUPS_TEST_PG (an Npgsql connection string that may create databases)
// and BACKUPS_TEST_S3 ("serviceUrl=http://127.0.0.1:9000;accessKey=...;secretKey=...") win; otherwise one container of
// each is started and reused by every run on the machine. Each caller gets a database or bucket of its own.
public static class TestServers
{
    private const string PostgresImage = "postgres:18";
    private const string RustfsImage = "ghcr.io/rustfs/rustfs:1.0.3";
    private const string Label = "shiplean.backups.tests";
    private const string S3AccessKey = "backups";
    private const string S3SecretKey = "backups-secret";
    private const int S3Port = 9000;

    private static readonly Lazy<Task<string>> Postgres = new(StartPostgresAsync);
    private static readonly Lazy<Task<S3Server>> S3 = new(StartS3Async);
    private static readonly ConcurrentBag<string> Databases = [];
    private static readonly Lazy<string> PgTools = new(AddPgToolsToPath);

    // The folder of the pg_dump and pg_restore wrappers. Reading it also puts that folder first on this process's PATH,
    // unless a pg_dump 18 is there already.
    public static string PgToolsPath => PgTools.Value;

    // A new, empty database, as its connection string. Settings is what follows its name in CREATE DATABASE.
    public static async Task<string> NewDatabaseAsync(string settings = "")
    {
        var server = new NpgsqlConnectionStringBuilder(await Postgres.Value);
        var database = $"backups_test_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(server.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE {database} {settings}";
            await command.ExecuteNonQueryAsync();
        }

        Databases.Add(database);
        server.Database = database;
        return server.ConnectionString;
    }

    // Drops the databases this process made: the server is reused, and each one left behind takes memory and disk of it.
    public static async Task DropDatabasesAsync()
    {
        if (Databases.IsEmpty)
        {
            return;
        }

        await using var connection = new NpgsqlConnection(await Postgres.Value);
        await connection.OpenAsync();
        while (Databases.TryTake(out var database))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP DATABASE IF EXISTS {database} WITH (FORCE)";
            await command.ExecuteNonQueryAsync();
        }
    }

    // A new, empty bucket, as a destination that keeps its objects under prefix.
    public static async Task<S3DestinationConfig> NewBucketAsync(string prefix = "")
    {
        var server = await S3.Value;
        var bucket = $"backups-test-{Guid.NewGuid():N}";
        var config = new S3DestinationConfig("us-east-1", server.ServiceUrl, bucket, prefix, true, server.AccessKey, server.SecretKey);
        using var client = CreateClient(config);
        await client.PutBucketAsync(bucket);
        return config;
    }

    // An SDK client of the test's own, for looking at what was left in the bucket.
    public static AmazonS3Client CreateClient(S3DestinationConfig config) =>
        new(
            new BasicAWSCredentials(config.AccessKeyId, config.SecretKey),
            new AmazonS3Config { ServiceURL = config.EndpointUrl, ForcePathStyle = true, AuthenticationRegion = config.Region });

    private static async Task<string> StartPostgresAsync()
    {
        var configured = Environment.GetEnvironmentVariable("BACKUPS_TEST_PG");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        await using var startLock = await TakeStartLockAsync();
        var container = new PostgreSqlBuilder(PostgresImage)
            .WithUsername("backups")
            .WithPassword("backups-secret")
            // Every test process on the machine connects to this one server, which outgrows Docker's 64 MB of shared
            // memory. Nothing in it has to survive a crash.
            .WithCommand("-c", "max_connections=500", "-c", "fsync=off")
            .WithCreateParameterModifier(parameters => (parameters.HostConfig ??= new()).ShmSize = 1L << 30)
            .WithReuse(true)
            .WithLabel(Label, "postgres-18")
            .Build();
        await container.StartAsync();
        return container.GetConnectionString();
    }

    private static async Task<S3Server> StartS3Async()
    {
        var configured = Environment.GetEnvironmentVariable("BACKUPS_TEST_S3");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var settings = new DbConnectionStringBuilder { ConnectionString = configured };
            return new S3Server((string)settings["serviceUrl"], (string)settings["accessKey"], (string)settings["secretKey"]);
        }

        await using var startLock = await TakeStartLockAsync();
        var container = new ContainerBuilder(RustfsImage)
            .WithEnvironment("RUSTFS_ACCESS_KEY", S3AccessKey)
            .WithEnvironment("RUSTFS_SECRET_KEY", S3SecretKey)
            .WithEnvironment("RUSTFS_VOLUMES", "/data")
            // World-writable: the image runs as an unprivileged user, and a plain tmpfs mount is root-only.
            .WithCreateParameterModifier(parameters => (parameters.HostConfig ??= new()).Tmpfs = new Dictionary<string, string> { ["/data"] = "rw,mode=1777" })
            .WithPortBinding(S3Port, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(S3Port).ForPath("/health/ready")))
            .WithReuse(true)
            .WithLabel(Label, "rustfs-1.0.3")
            .Build();
        await container.StartAsync();
        return new S3Server($"http://{container.Hostname}:{container.GetMappedPublicPort(S3Port)}", S3AccessKey, S3SecretKey);
    }

    // Reuse looks for a container and then creates one, so two processes starting together would each create one, and
    // neither could be reused afterwards. A lock file that every worktree sees makes them take turns.
    private static async Task<FileStream> TakeStartLockAsync()
    {
        // Not TMPDIR, which can differ from one shell to the next.
        var folder = OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp";
        var path = Path.Combine(folder, "shiplean-backups-tests.lock");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), limit.Token);
            }
        }
    }

    private static string AddPgToolsToPath()
    {
        var tools = Path.Combine(RepositoryRoot(), "tests", "tools");
        if (!HasPgDump18())
        {
            Environment.SetEnvironmentVariable("PATH", $"{tools}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}");
        }

        return tools;
    }

    private static bool HasPgDump18()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("pg_dump", "--version") { RedirectStandardOutput = true })!;
            var version = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return version.Contains(" 18.", StringComparison.Ordinal);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string RepositoryRoot([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", ".."));

    private sealed record S3Server(string ServiceUrl, string AccessKey, string SecretKey);
}
