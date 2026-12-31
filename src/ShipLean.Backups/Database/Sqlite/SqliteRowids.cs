namespace ShipLean.Backups;

// The rowids of the tables where SQLite could change them: those with a rowid and no INTEGER PRIMARY KEY. For each, the
// count, the highest and a sum, taken modulo a prime so that it can't overflow. Rowids swapped between rows would not
// show, and SQLite has no reason to swap them.
internal static class SqliteRowids
{
    // A table without a primary key, or with one that has an index ending in the rowid (cid -1). An INTEGER PRIMARY KEY
    // is the rowid and has no index, and a WITHOUT ROWID table's index has no rowid.
    private const string Tables = """
        SELECT name, '' FROM sqlite_schema AS t
        WHERE type = 'table' AND name NOT LIKE 'sqlite~_%' ESCAPE '~' AND sql NOT LIKE 'CREATE VIRTUAL%'
          AND (NOT EXISTS (SELECT 1 FROM pragma_table_info(t.name) WHERE pk > 0)
            OR EXISTS (SELECT 1 FROM pragma_index_list(t.name) AS l, pragma_index_xinfo(l.name) AS x
                       WHERE l.origin = 'pk' AND x.cid = -1))
        """;

    // The statement for one table, under a name of the rowid that no column has taken. NOT INDEXED reads the table
    // itself. There is no statement when columns have taken all three names, as nothing can then ask for the rowid.
    private const string Statement = """
        WITH taken AS (SELECT lower(name) AS name FROM pragma_table_xinfo($value)),
             free AS (SELECT column1 AS rowid_name FROM (VALUES ('rowid'), ('_rowid_'), ('oid'))
                      WHERE column1 NOT IN (SELECT name FROM taken) LIMIT 1)
        SELECT printf(
          'SELECT count(*) || '' '' || ifnull(max(%s), '''') || '' '' || ifnull(sum(%s %% 1000000007), 0) FROM main."%w" NOT INDEXED',
          rowid_name, rowid_name, $value)
        FROM free
        """;

    public static IReadOnlyDictionary<string, string> Read(SqliteSession session)
    {
        var rowids = new Dictionary<string, string>();
        foreach (var (table, _) in session.Pairs(Tables))
        {
            if (session.Text(Statement, table) is { } statement)
            {
                rowids.Add(table, session.Text(statement)!);
            }
        }

        return rowids;
    }

    public static void Require(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var changed = before.FirstOrDefault(table => after.GetValueOrDefault(table.Key) != table.Value).Key;
        if (changed is not null)
        {
            throw new DatabaseCopyException($"SQLite changed the rowids of table '{changed}' while compacting the copy, so it can't be used.");
        }
    }
}
