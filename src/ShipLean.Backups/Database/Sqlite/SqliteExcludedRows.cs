using System.Text.RegularExpressions;

namespace ShipLean.Backups;

// Empties tables of a copy so that nothing of their rows stays in the file: neither in the tables, nor in a full-text
// index or in the planner's samples. The session has foreign keys off; triggers are turned off here, so nothing else
// changes. The deleted bytes are still in the file until it is copied with VACUUM INTO. A full-text index over a view of
// an emptied table is not found: the app lists that index too.
internal static partial class SqliteExcludedRows
{
    // SQLite quotes the name (%w), as a name can't be a parameter.
    private const string Named = "SELECT name FROM sqlite_schema WHERE type = 'table' AND name = $value COLLATE NOCASE";
    private const string DeleteFrom = """SELECT printf('DELETE FROM main."%w"', $value)""";
    private const string DeleteAll = """SELECT printf('INSERT INTO main."%w"("%w") VALUES(''delete-all'')', $value, $value)""";
    private const string Optimize = """SELECT printf('INSERT INTO main."%w"("%w") VALUES(''optimize'')', $value, $value)""";
    private const string Rebuild = """SELECT printf('INSERT INTO main."%w"("%w") VALUES(''rebuild'')', $value, $value)""";
    private const string SqlOf = "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = $value";
    private const string FullTextTables = "SELECT name, sql FROM sqlite_schema WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE%'";
    private const string DeleteSamples = "DELETE FROM main.sqlite_stat4 WHERE tbl = $value";

    public static void Remove(SqliteSession session, IReadOnlyList<string> excluded)
    {
        // All of them are looked up before any is emptied.
        var tables = excluded.Select(table => session.Text(Named, table)
            ?? throw new DatabaseCopyException($"Table '{table}' is excluded from the backup, but the database has no table of that name."))
            .ToList();

        session.DisableTriggers();
        session.Text("PRAGMA journal_mode = DELETE");
        foreach (var table in tables)
        {
            Empty(session, table);
        }

        // With its triggers off, an index over an emptied table still holds the words until it reads the table again.
        var stale = session.Pairs(FullTextTables)
            .Where(index => ContentOf(index.Sql) is { } content && tables.Contains(content, StringComparer.OrdinalIgnoreCase))
            .Where(index => !tables.Contains(index.Name))
            .ToList();
        foreach (var index in stale)
        {
            session.Run(session.Text(Rebuild, index.Name)!);
        }

        if (session.Text(Named, "sqlite_stat4") is not null)
        {
            foreach (var table in tables)
            {
                session.Run(DeleteSamples, table);
            }
        }
    }

    private static void Empty(SqliteSession session, string table)
    {
        var sql = session.Text(SqlOf, table)!;
        var fullText = FullText().Match(sql);

        // An FTS5 table without content of its own can't be emptied with DELETE.
        if (fullText.Success && fullText.Groups["version"].Value == "5" && ContentOf(sql) is not null)
        {
            session.Run(session.Text(DeleteAll, table)!);
            return;
        }

        session.Run(session.Text(DeleteFrom, table)!);

        // A full-text index keeps deleted words until its parts are merged.
        if (fullText.Success)
        {
            session.Run(session.Text(Optimize, table)!);
        }
    }

    // The content= option of a full-text table: a table's name, "" for none, or null when the table keeps its own.
    private static string? ContentOf(string sql)
    {
        if (!FullText().IsMatch(sql))
        {
            return null;
        }

        var content = Content().Match(sql);
        return content.Success ? content.Groups["name"].Value : null;
    }

    [GeneratedRegex(@"^CREATE\s+VIRTUAL\s+TABLE\s.*?\sUSING\s+fts(?<version>[345])\b", RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex FullText();

    [GeneratedRegex("""\bcontent\s*=\s*(?:'(?<name>[^']*)'|"(?<name>[^"]*)"|\[(?<name>[^\]]*)\]|`(?<name>[^`]*)`|(?<name>\w*))""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Content();
}
