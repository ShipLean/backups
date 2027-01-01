using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;
using ShipLean.Backups.Cli;
using ShipLean.Backups.Tests.Support;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// What someone does after losing the app: download the bucket, then run the restore commands and pg_restore.
public static class Restore
{
    // Everything in the bucket, with its folders kept.
    public static async Task<IReadOnlyList<string>> DownloadAsync(S3DestinationConfig bucket, string folder)
    {
        using var client = TestServers.CreateClient(bucket);
        var keys = await KeysAsync(bucket);
        foreach (var key in keys)
        {
            var path = Path.Combine(folder, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var found = await client.GetObjectAsync(bucket.Bucket, key);
            await using var file = File.Create(path);
            await found.ResponseStream.CopyToAsync(file);
        }

        return keys;
    }

    public static async Task<IReadOnlyList<string>> KeysAsync(S3DestinationConfig bucket)
    {
        using var client = TestServers.CreateClient(bucket);
        var listed = await client.ListObjectsV2Async(new Amazon.S3.Model.ListObjectsV2Request { BucketName = bucket.Bucket });
        return (listed.S3Objects ?? []).Select(o => o.Key).Order(StringComparer.Ordinal).ToList();
    }

    // Runs a restore command as the app's image does, with the passphrase typed in.
    public static async Task<(int Exit, string Error)> CliAsync(string passphrase, string store, params string[] args)
    {
        var error = new StringWriter();
        var options = new BackupCliOptions(ConsumerApp.Options, _ => new FolderStore(store), "APP_FILES_*", FileCopyMode.OneObjectPerFile);
        var exit = await BackupCli.RunAsync(
            args, new StringReader(passphrase + "\n"), TextWriter.Null, error, new ConfigurationBuilder().Build(), options);
        return (exit, error.ToString());
    }

    // pg_restore into a new, empty database, which is returned. The dump has to lie under /tmp.
    public static async Task<string> DatabaseAsync(string dump)
    {
        _ = TestServers.PgToolsPath;
        var target = new NpgsqlConnectionStringBuilder(await TestServers.NewDatabaseAsync());
        var start = new ProcessStartInfo("pg_restore") { RedirectStandardError = true };
        foreach (var argument in new[]
        {
            "--exit-on-error", "--no-owner", "--no-privileges",
            "--dbname", $"host={target.Host} port={target.Port} user={target.Username} dbname={target.Database}", dump,
        })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["PGPASSWORD"] = target.Password;
        using var process = Process.Start(start)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.ShouldBe(0, errors);
        return target.ConnectionString;
    }

    // Every row of every table and view, every sequence's state, and the columns, indexes and constraints.
    public static async Task<IReadOnlyList<string>> ContentAsync(string connectionString, params string[] tables)
    {
        await using var database = NpgsqlDataSource.Create(connectionString);
        var lines = new List<string>();
        foreach (var table in tables)
        {
            // The table names are the tests' own.
            await AddAsync(database, string.Concat("SELECT '", table, " ' || t::text FROM ", table, " t ORDER BY 1"), lines);
        }

        await AddAsync(database, "SELECT 'sequence ' || sequencename || ' ' || coalesce(last_value::text, 'unused') FROM pg_sequences ORDER BY 1", lines);
        await AddAsync(database, "SELECT 'column ' || table_name || '.' || column_name || ' ' || data_type FROM information_schema.columns WHERE table_schema = 'public' ORDER BY 1", lines);
        await AddAsync(database, "SELECT 'index ' || indexdef FROM pg_indexes WHERE schemaname = 'public' ORDER BY 1", lines);
        await AddAsync(database, "SELECT 'constraint ' || conname || ' ' || pg_get_constraintdef(oid) FROM pg_constraint WHERE connamespace = 'public'::regnamespace ORDER BY 1", lines);
        return lines;
    }

    private static async Task AddAsync(NpgsqlDataSource database, string sql, List<string> lines)
    {
        await using var command = database.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }
    }
}
