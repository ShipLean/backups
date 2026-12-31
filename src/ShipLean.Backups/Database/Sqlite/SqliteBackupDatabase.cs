using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace ShipLean.Backups;

// A copy of a live SQLite database, made with VACUUM INTO while the app writes. The copy holds the committed rows only.
// In WAL mode writers carry on; with a rollback journal their commits wait until the copy is made.
//
// The copy is plain database text on disk until it has been written to the output: it is a temporary file that only
// its owner can read, in <SettingsPrefix>TEMP, and it is deleted with anything SQLite put beside it, also when the copy
// fails or is cancelled. A killed process leaves it for BackupTempFiles.SweepOld.
//
// A plain VACUUM may give the rows new rowids, which a full-text index over a table points at, so the copy is only made
// with VACUUM INTO: once from the live database and, after excluded rows are deleted, once more to drop their bytes.
// SQLite keeps rowids in VACUUM INTO from 3.28.0 on but doesn't document it, so an older library is refused and the
// second copy's rowids are compared with the first's. The first can't be compared with the live database while the app
// writes: VACUUM INTO can't run in a transaction that could have read the same state.
//
// Disk space, as a multiple of the database's size, all of it in <SettingsPrefix>TEMP: 1, or 2 with excluded rows (the
// first copy, then its rollback journal or the second copy). Nothing goes to SQLite's own temporary folder: what it
// would put there is held in memory, at most about the size of the full-text indexes that excluded rows rebuild.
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
            await using var first = tempFiles.CreatePath();
            folder = Path.GetDirectoryName(first.Name)!;
            await using var second = options.ExcludeRowsOf.Count > 0 ? tempFiles.CreatePath() : null;
            var result = second ?? first;
            try
            {
                // SQLite works on the calling thread, so it gets one of its own to wait on.
                await Task.Run(() => Prepare(first.Name, second?.Name, cancellationToken), cancellationToken);
                await result.CopyToAsync(output, cancellationToken);
            }
            finally
            {
                // Before the files themselves go, so that the sweep still finds them if this is cut short.
                DeleteSidecars(first.Name);
                DeleteSidecars(result.Name);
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

    private static void DeleteSidecars(string path)
    {
        foreach (var sidecar in Sidecars)
        {
            File.Delete(path + sidecar);
        }
    }

    // second is where the copy goes once excluded rows are gone from first, and null when no rows are excluded.
    private void Prepare(string first, string? second, CancellationToken cancellationToken)
    {
        SqliteLibrary.Require(raw.sqlite3_libversion_number());
        var live = LiveConnectionString();
        try
        {
            CopyLive(live, first, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            // Such as a password for a SQLite that can't encrypt. The message doesn't quote it.
            throw new DatabaseCopyException($"The database could not be opened: {exception.Message}", exception);
        }

        if (second is null)
        {
            using var copy = OpenCopy(first, live.Password, cancellationToken);
            Check(copy);
            return;
        }

        IReadOnlyDictionary<string, string> rowids;
        using (var copy = OpenCopy(first, live.Password, cancellationToken))
        {
            SqliteExcludedRows.Remove(copy, options.ExcludeRowsOf);
            rowids = SqliteRowids.Read(copy);
            copy.Run("VACUUM INTO $value", second);
        }

        using var compacted = OpenCopy(second, live.Password, cancellationToken);
        SqliteRowids.Require(rowids, SqliteRowids.Read(compacted));
        Check(compacted);
    }

    private SqliteSession OpenCopy(string path, string password, CancellationToken cancellationToken)
    {
        var copy = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Password = password,
            ForeignKeys = false,
            Pooling = false,
        };
        return SqliteSession.Open(copy.ConnectionString, clock, cancellationToken);
    }

    private static void Check(SqliteSession copy)
    {
        var check = copy.Text("PRAGMA quick_check(1)");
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

        live.DataSource = SqliteDataSource.WithoutCacheAndMode(live.DataSource);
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
