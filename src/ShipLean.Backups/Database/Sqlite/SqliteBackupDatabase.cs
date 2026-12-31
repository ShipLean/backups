using Microsoft.Data.Sqlite;

namespace ShipLean.Backups;

// A copy of a live SQLite database, made with VACUUM INTO while the app writes. The copy holds the committed rows only.
// In WAL mode writers carry on; with a rollback journal their commits wait until the copy is made.
//
// The copy is plain database text on disk until it has been written to the output: it is a temporary file that only
// its owner can read, in <SettingsPrefix>TEMP, and it is deleted with anything SQLite put beside it, also when the copy
// fails or is cancelled. A killed process leaves it for BackupTempFiles.SweepOld.
internal sealed class SqliteBackupDatabase(string connectionString, SqliteCopyOptions options, BackupTempFiles tempFiles) : IBackupDatabase
{
    private static readonly string[] Sidecars = ["-journal", "-wal", "-shm"];

    public string Extension => "sqlite";

    public async Task CopyAsync(Stream output, CancellationToken cancellationToken)
    {
        var folder = "";
        try
        {
            await using var temporary = tempFiles.CreatePath();
            folder = Path.GetDirectoryName(temporary.Name)!;
            try
            {
                // SQLite works on the calling thread, so it gets one of its own to wait on.
                await Task.Run(() => Prepare(temporary.Name, cancellationToken), cancellationToken);
                await temporary.CopyToAsync(output, cancellationToken);
            }
            finally
            {
                // Before the file itself goes, so that the sweep still finds them if this is cut short.
                foreach (var sidecar in Sidecars)
                {
                    File.Delete(temporary.Name + sidecar);
                }
            }
        }
        catch (SqliteException) when (cancellationToken.IsCancellationRequested)
        {
            // An interrupted statement.
            throw new OperationCanceledException(cancellationToken);
        }
        catch (SqliteException exception)
        {
            throw SqliteCopyFailure.From(exception, folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new DatabaseCopyException($"The database copy could not be written: {exception.Message}", exception);
        }
    }

    private void Prepare(string path, CancellationToken cancellationToken)
    {
        var live = LiveConnectionString();
        CopyLive(live, path, cancellationToken);

        var copy = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Password = live.Password,
            ForeignKeys = false,
            Pooling = false,
        };
        using var session = SqliteSession.Open(copy.ConnectionString, cancellationToken);
        if (options.ExcludeRowsOf.Count > 0)
        {
            SqliteExcludedRows.Remove(session, options.ExcludeRowsOf);
        }

        var check = session.Text("PRAGMA quick_check(1)");
        if (check != "ok")
        {
            throw new DatabaseCopyException($"The copy of the database did not pass SQLite's check: {check}");
        }
    }

    private SqliteConnectionStringBuilder LiveConnectionString()
    {
        SqliteConnectionStringBuilder live;
        try
        {
            live = new SqliteConnectionStringBuilder(connectionString) { Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        }
        catch (ArgumentException)
        {
            // The message can quote a piece of the connection string, and so of a password.
            throw new DatabaseCopyException("The SQLite connection string can't be read.");
        }

        // SQLite opens an empty name as a new, empty database, which would pass for a good backup.
        return string.IsNullOrWhiteSpace(live.DataSource)
            ? throw new DatabaseCopyException("The SQLite connection string names no database file.")
            : live;
    }

    private static void CopyLive(SqliteConnectionStringBuilder live, string path, CancellationToken cancellationToken)
    {
        string? file = null;
        var hadLog = true;
        try
        {
            using var session = SqliteSession.Open(live.ConnectionString, cancellationToken);
            file = session.FileName;
            hadLog = File.Exists(file + "-wal");
            session.Run("VACUUM INTO $value", path);
        }
        finally
        {
            if (!hadLog && File.Exists(file + "-wal"))
            {
                RemoveLog(live);
            }
        }
    }

    // Reading a WAL database that nothing else has open creates -wal and -shm, and a read-only connection leaves them.
    // A connection that may write removes them as it closes, and SQLite does so only when it is the last one.
    private static void RemoveLog(SqliteConnectionStringBuilder live)
    {
        var writable = new SqliteConnectionStringBuilder(live.ConnectionString) { Mode = SqliteOpenMode.ReadWrite };
        try
        {
            using var session = SqliteSession.Open(writable.ConnectionString, CancellationToken.None);
            session.Text("PRAGMA schema_version");
        }
        catch (SqliteException)
        {
            // The two files stay, as after any reader. The copy, or the reason it failed, matters more.
        }
    }
}
