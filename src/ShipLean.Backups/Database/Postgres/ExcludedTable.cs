namespace ShipLean.Backups.Database.Postgres;

// A table whose rows are left out of the dump. Both names are exactly as the database has them, capitals included, and
// neither can hold a dot: the one dot is what separates them.
internal sealed record ExcludedTable(string Schema, string Name)
{
    // For pg_dump, which reads a name as a pattern: in double quotes every character stands for itself, and a double
    // quote is written twice.
    public string Pattern => $"{Quote(Schema)}.{Quote(Name)}";

    public static IReadOnlyList<ExcludedTable> ParseAll(PostgresCopyOptions? options) =>
        (options?.ExcludeRowsOf ?? []).Select(Parse).ToList();

    public override string ToString() => $"{Schema}.{Name}";

    private static ExcludedTable Parse(string table)
    {
        var parts = table?.Split('.');
        return parts is [{ Length: > 0 } schema, { Length: > 0 } name]
            ? new ExcludedTable(schema, name)
            : throw new ArgumentException($"A table to leave out is named schema.table, not '{table}'.", nameof(table));
    }

    private static string Quote(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
