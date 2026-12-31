using Microsoft.Data.Sqlite;

namespace ShipLean.Backups;

// A copy of a live SQLite database, made with VACUUM INTO while the app writes. The copy holds the committed rows only.
// In WAL mode writers carry on; with a rollback journal their commits wait until the copy is made.
//
// The copy is plain database text on disk until it has been written to the output: it is a temporary file that only
// its owner can read, in <SettingsPrefix>TEMP, and it is deleted with anything SQLite put beside it, also when the copy
// fails or is cancelled. A killed process leaves it for BackupTempFiles.SweepOld.
//
// Disk space, as a multiple of the database's size: the temporary folder needs 1, and up to 2 with excluded rows, for
// the copy and its rollback journal. Excluded rows also need 1 in SQLite's own temporary folder (SQLITE_TMPDIR, TMPDIR
// or /var/tmp), where VACUUM writes a plain copy that has no name there.
internal sealed class SqliteBackupDatabase(
    string connectionString, SqliteCopyOptions options, BackupTempFiles tempFiles, TimeProvider clock) : IBackupDatabase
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
        try
        {
            CopyLive(live, path, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            // Such as a password for a SQLite that can't encrypt. The message doesn't quote it.
            throw new DatabaseCopyException($"The database could not be opened: {exception.Message}", exception);
        }

        var copy = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Password = live.Password,
            ForeignKeys = false,
            Pooling = false,
        };
        using var session = SqliteSession.Open(copy.ConnectionString, clock, cancellationToken);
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

    // What the app's connection string says, but read-only, unpooled and with a cache of its own: in a shared cache the
    // copy would take table locks against the app's own connections.
    private SqliteConnectionStringBuilder LiveConnectionString()
    {
        SqliteConnectionStringBuilder live;
        try
        {
            live = new SqliteConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            // The message can quote a piece of the connection string, and so of a password.
            throw new DatabaseCopyException("The SQLite connection string can't be read.");
        }

        // SQLite opens an empty name as a new, empty database, which would pass for a good backup, as one in memory would.
        if (string.IsNullOrWhiteSpace(live.DataSource))
        {
            throw new DatabaseCopyException("The SQLite connection string names no database file.");
        }

        if (live.Mode == SqliteOpenMode.Memory || SqliteDataSource.IsInMemory(live.DataSource))
        {
            throw new DatabaseCopyException("The SQLite database is in memory, and only one in a file can be copied.");
        }

        live.DataSource = SqliteDataSource.WithoutCache(live.DataSource);
        live.Mode = SqliteOpenMode.ReadOnly;
        live.Cache = SqliteCacheMode.Private;
        live.Pooling = false;
        live.DefaultTimeout = SqliteSession.StepSeconds;
        return live;
    }

    private void CopyLive(SqliteConnectionStringBuilder live, string path, CancellationToken cancellationToken)
    {
        string? file = null;
        var hadLog = true;
        try
        {
            using var session = SqliteSession.Open(live.ConnectionString, clock, cancellationToken);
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
    private void RemoveLog(SqliteConnectionStringBuilder live)
    {
        var writable = new SqliteConnectionStringBuilder(live.ConnectionString) { Mode = SqliteOpenMode.ReadWrite };
        try
        {
            using var session = SqliteSession.Open(writable.ConnectionString, clock, CancellationToken.None);
            session.Text("PRAGMA schema_version");
        }
        catch (SqliteException)
        {
            // The two files stay, as after any reader. The copy, or the reason it failed, matters more.
        }
    }
}
