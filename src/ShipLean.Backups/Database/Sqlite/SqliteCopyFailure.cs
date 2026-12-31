using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace ShipLean.Backups;

// SQLite's messages name files, tables and constraints, never the password.
internal static class SqliteCopyFailure
{
    public static DatabaseCopyException From(SqliteException exception, string temporaryFolder) =>
        exception.SqliteErrorCode == raw.SQLITE_FULL
            ? new($"The disk is full. The database is copied in the temporary folder '{temporaryFolder}'.", exception)
            : new($"The database could not be copied: {exception.Message}", exception);
}
