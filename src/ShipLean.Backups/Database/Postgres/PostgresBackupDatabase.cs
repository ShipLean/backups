using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace ShipLean.Backups.Database.Postgres;

// Writes `pg_dump --format=custom` of the database the connection string names; the string is asked for on every copy.
// The binary is <SettingsPrefix>PG_DUMP, or pg_dump on PATH. The rows of the tables in ExcludeRowsOf are left out, and
// a copy fails when one of them is not there: pg_dump itself says nothing about a name that matches no table.
public sealed class PostgresBackupDatabase(
    BackupsOptions options, IConfiguration configuration, Func<string> connectionString, PostgresCopyOptions? copyOptions = null)
    : IBackupDatabase
{
    // 'r' a table, 'm' a materialized view, 'p' a partitioned table.
    private const string TableKind =
        "SELECT c.relkind::text FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace "
        + "WHERE n.nspname = @schema AND c.relname = @table";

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

            await CheckExcludedAsync(connection, cancellationToken);
            var stderr = new PgDumpStderr(new NpgsqlConnectionStringBuilder(connection).Password, connection);
            await RunAsync(startInfo, binary, stderr, output, cancellationToken);
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    private async Task CheckExcludedAsync(string connection, CancellationToken cancellationToken)
    {
        if (_excluded.Count == 0)
        {
            return;
        }

        foreach (var table in _excluded)
        {
            var kind = await ReadKindAsync(connection, table, cancellationToken);
            if (kind == "p")
            {
                // pg_dump would take the name and still copy every partition's rows.
                throw new DatabaseCopyException($"The rows of '{table}' can't be left out: it is partitioned. Name its partitions.");
            }

            if (kind is not ("r" or "m"))
            {
                throw new DatabaseCopyException($"The rows of '{table}' can't be left out: there is no table of that name.");
            }
        }
    }

    private static async Task<string?> ReadKindAsync(string connection, ExcludedTable table, CancellationToken cancellationToken)
    {
        try
        {
            var unpooled = new NpgsqlConnectionStringBuilder(connection) { Pooling = false };
            await using var open = new NpgsqlConnection(unpooled.ConnectionString);
            await open.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(TableKind, open);
            command.Parameters.AddWithValue("schema", table.Schema);
            command.Parameters.AddWithValue("table", table.Name);
            return (string?)await command.ExecuteScalarAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The type and the server's code only: a message of the driver can quote the connection string.
            var code = exception is PostgresException postgres ? $" {postgres.SqlState}" : "";
            throw new DatabaseCopyException(
                $"The database could not be checked for the tables to leave out: {exception.GetType().Name}{code}.");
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
                $"pg_dump was not found at '{binary}'. The image includes it; on a source build set {BinaryKey}.", exception);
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
