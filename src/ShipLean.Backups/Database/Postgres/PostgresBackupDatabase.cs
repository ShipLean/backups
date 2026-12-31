using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace ShipLean.Backups.Database.Postgres;

// Writes `pg_dump --format=custom` of the database the connection string names; the string is asked for on every copy.
// The binary is <SettingsPrefix>PG_DUMP, or pg_dump on PATH. The rows of the tables in ExcludeRowsOf are left out, and
// a copy fails when that can't be done or the dump would not restore: pg_dump itself says nothing about either.
public sealed class PostgresBackupDatabase(
    BackupsOptions options, IConfiguration configuration, Func<string> connectionString, PostgresCopyOptions? copyOptions = null)
    : IBackupDatabase
{
    private readonly IReadOnlyList<ExcludedTable> _excluded = ExcludedTable.ParseAll(copyOptions);

    public string Extension => "dump";

    private string BinaryKey => $"{options.SettingsPrefix}PG_DUMP";

    public async Task CopyAsync(Stream output, CancellationToken cancellationToken)
    {
        var connection = connectionString();
        if (string.IsNullOrWhiteSpace(connection))
        {
            throw new DatabaseCopyException("The database connection string is not set.");
        }

        var binary = string.IsNullOrWhiteSpace(configuration[BinaryKey]) ? "pg_dump" : configuration[BinaryKey]!;
        var home = Directory.CreateTempSubdirectory($"{options.Product}-pgdump-");
        try
        {
            var startInfo = PgDumpStartInfo.Create(
                connection, binary, home.FullName, new Dictionary<string, string?>(new ProcessStartInfo().Environment), $"{options.Product}-backup");
            foreach (var table in _excluded)
            {
                startInfo.ArgumentList.Add($"--exclude-table-data={table.Pattern}");
            }

            // Only used to leave rows out. It stays open while pg_dump runs, which reads through its snapshot.
            await using var holder = _excluded.Count == 0 ? null : Unpooled(connection);
            if (holder is not null)
            {
                var snapshot = await ExcludedRowsCheck.RunAsync(holder, _excluded, cancellationToken);
                startInfo.ArgumentList.Add($"--snapshot={snapshot}");

                // pg_dump reads its arguments in the database's encoding unless told: a name outside ASCII would not
                // match, and its rows would be copied. Only then, since the dump is written in that encoding too, which
                // fails for a SQL_ASCII database that holds other bytes.
                if (!_excluded.All(table => Ascii.IsValid(table.Pattern)))
                {
                    startInfo.Environment["PGCLIENTENCODING"] = "UTF8";
                }
            }

            var stderr = new PgDumpStderr(new NpgsqlConnectionStringBuilder(connection).Password, connection);
            await RunAsync(startInfo, binary, stderr, output, cancellationToken);
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    private static NpgsqlConnection Unpooled(string connection)
    {
        try
        {
            return new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { Pooling = false }.ConnectionString);
        }
        catch (ArgumentException)
        {
            // pg_dump falls back to its own default host; the check before it can't.
            throw new DatabaseCopyException("The database connection string has to name a host when rows of tables are left out.");
        }
    }

    private async Task RunAsync(ProcessStartInfo startInfo, string binary, PgDumpStderr stderr, Stream output, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception exception)
        {
            throw new DatabaseCopyException(
                $"pg_dump could not be started from '{binary}'. Install the PostgreSQL client tools, at least as new as the server, "
                + $"or set {BinaryKey} to the path of pg_dump.",
                exception);
        }

        var errors = ReadErrorsAsync(process, stderr);
        try
        {
            await using (cancellationToken.Register(() => Kill(process)))
            {
                await process.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken);
                await process.WaitForExitAsync(cancellationToken);
            }
        }
        catch
        {
            // Any failure, a full disk or a throwing encryptor as much as a cancel: pg_dump would stay blocked on a full
            // stdout pipe and the stderr read below would never end.
            Kill(process);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            await errors;
        }

        if (process.ExitCode != 0)
        {
            var detail = stderr.ToString();
            throw new DatabaseCopyException(
                $"pg_dump failed with exit code {process.ExitCode}" + (detail.Length == 0 ? "." : $": {detail}"));
        }
    }

    private static async Task ReadErrorsAsync(Process process, PgDumpStderr stderr)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                stderr.Add(line);
            }
        }
        catch (IOException)
        {
            // A broken stderr only loses the detail of a failure; it must not replace the error being thrown.
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
    }
}
