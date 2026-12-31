using Npgsql;

namespace ShipLean.Backups.Database.Postgres;

// What has to hold before pg_dump may leave rows out: the dump must leave out what was asked for, and still restore.
internal static class ExcludedRowsCheck
{
    private const string Begin = "BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ, READ ONLY";

    private const string ExportSnapshot = "SELECT pg_catalog.pg_export_snapshot()";

    private const string Kind =
        "SELECT c.relkind::text FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace "
        + "WHERE n.nspname = @schema AND c.relname = @table";

    private const string Children =
        "SELECT cn.nspname::text, c.relname::text FROM pg_catalog.pg_inherits i "
        + "JOIN pg_catalog.pg_class p ON p.oid = i.inhparent JOIN pg_catalog.pg_namespace pn ON pn.oid = p.relnamespace "
        + "JOIN pg_catalog.pg_class c ON c.oid = i.inhrelid JOIN pg_catalog.pg_namespace cn ON cn.oid = c.relnamespace "
        + "WHERE pn.nspname = @schema AND p.relname = @table ORDER BY 1, 2";

    // A foreign key that is not validated is restored without looking at the rows.
    private const string ReferencingTables =
        "SELECT fn.nspname::text, f.relname::text FROM pg_catalog.pg_constraint k "
        + "JOIN pg_catalog.pg_class f ON f.oid = k.conrelid JOIN pg_catalog.pg_namespace fn ON fn.oid = f.relnamespace "
        + "JOIN pg_catalog.pg_class t ON t.oid = k.confrelid JOIN pg_catalog.pg_namespace tn ON tn.oid = t.relnamespace "
        + "WHERE k.contype = 'f' AND k.convalidated AND f.relkind = 'r' AND tn.nspname = @schema AND t.relname = @table "
        + "ORDER BY 1, 2";

    // Opens connection, checks in a transaction and returns that transaction's snapshot, for pg_dump to read the same
    // catalog: a table renamed or added later can't slip past what was checked. The snapshot can be taken over only
    // while the connection stays open.
    public static async Task<string> RunAsync(
        NpgsqlConnection connection, IReadOnlyList<ExcludedTable> excluded, CancellationToken cancellationToken)
    {
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using (var begin = new NpgsqlCommand(Begin, connection))
            {
                await begin.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var export = new NpgsqlCommand(ExportSnapshot, connection);
            var snapshot = (string)(await export.ExecuteScalarAsync(cancellationToken))!;
            foreach (var table in excluded)
            {
                await CheckAsync(connection, table, excluded, cancellationToken);
            }

            return snapshot;
        }
        catch (Exception exception) when (exception is not DatabaseCopyException)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The type and the server's code only: a message of the driver can quote the connection string.
            var code = exception is PostgresException postgres ? $" {postgres.SqlState}" : "";
            throw new DatabaseCopyException(
                $"The database could not be checked for the tables to leave out: {exception.GetType().Name}{code}.");
        }
    }

    private static async Task CheckAsync(
        NpgsqlConnection connection, ExcludedTable table, IReadOnlyList<ExcludedTable> excluded, CancellationToken cancellationToken)
    {
        var refused = $"The rows of '{table}' can't be left out";
        await using (var command = Command(Kind, connection, table))
        {
            var kind = (string?)await command.ExecuteScalarAsync(cancellationToken);
            if (kind != "r")
            {
                throw new DatabaseCopyException($"{refused}: {Describe(kind)}.");
            }
        }

        // pg_dump leaves out the named table's own rows only.
        var child = await FirstKeptAsync(connection, Children, table, excluded, cancellationToken);
        if (child is not null)
        {
            throw new DatabaseCopyException($"{refused}: '{child}' inherits from it and is not left out too.");
        }

        // The restore would fail when it adds the key to rows that point at nothing.
        var referencing = await FirstKeptAsync(connection, ReferencingTables, table, excluded, cancellationToken);
        if (referencing is not null)
        {
            throw new DatabaseCopyException($"{refused}: '{referencing}' has a foreign key to it and is not left out too.");
        }
    }

    private static async Task<ExcludedTable?> FirstKeptAsync(
        NpgsqlConnection connection, string sql, ExcludedTable table, IReadOnlyList<ExcludedTable> excluded,
        CancellationToken cancellationToken)
    {
        await using var command = Command(sql, connection, table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var other = new ExcludedTable(reader.GetString(0), reader.GetString(1));
            if (!excluded.Contains(other))
            {
                return other;
            }
        }

        return null;
    }

    private static NpgsqlCommand Command(string sql, NpgsqlConnection connection, ExcludedTable table)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("schema", table.Schema);
        command.Parameters.AddWithValue("table", table.Name);
        return command;
    }

    private static string Describe(string? kind) => kind switch
    {
        null => "there is no table of that name",
        "v" => "it is a view, not an ordinary table",
        "m" => "it is a materialized view, not an ordinary table",
        "p" => "it is a partitioned table, not an ordinary one. Name its partitions",
        "f" => "it is a foreign table, not an ordinary one",
        "S" => "it is a sequence, not a table",
        _ => "it is not an ordinary table",
    };
}
