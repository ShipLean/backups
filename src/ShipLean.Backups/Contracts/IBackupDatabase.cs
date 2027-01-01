namespace ShipLean.Backups;

// ---------- C4 What a run copies. The app registers exactly one IBackupDatabase, any number of folders and at most one file source.
// Extension is "dump" (pg_dump custom format) or "sqlite". CopyAsync writes a consistent copy made while the app runs and
// never disposes output. A failure is a DatabaseCopyException whose message holds no password.
public interface IBackupDatabase
{
    string Extension { get; }
    Task CopyAsync(Stream output, CancellationToken cancellationToken);
}
