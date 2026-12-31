using System.Globalization;
using System.Runtime.CompilerServices;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// The app's files: the bytes in a folder, their names and content types in the database. A file's version is the time it
// was saved, and always later than any this key has had, the versions of a deleted file included.
public sealed class NotesFiles(NotesDatabase database, NotesFolders folders, BackupFileRules rules, TimeProvider clock) : IBackupFileSource
{
    private const string List = "SELECT key, version FROM files ORDER BY key";
    private const string Deleted = "SELECT key FROM deleted_files ORDER BY key";
    private const string Find = "SELECT version, content_type FROM files WHERE key = $key";

    private const string Save = """
        INSERT INTO files (key, version, content_type)
        SELECT $key, max($now, 1 + coalesce(max(version), 0)), $type
        FROM (SELECT version FROM files WHERE key = $key UNION ALL SELECT version FROM deleted_files WHERE key = $key)
        WHERE true
        ON CONFLICT (key) DO UPDATE SET version = excluded.version, content_type = excluded.content_type;
        DELETE FROM deleted_files WHERE key = $key;
        """;

    private const string Delete = """
        INSERT INTO deleted_files (key, version) SELECT key, version FROM files WHERE key = $key;
        DELETE FROM files WHERE key = $key;
        """;

    public BackupFileRules Rules => rules;

    public async IAsyncEnumerable<BackupFile> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var row in await database.QueryAsync(List))
        {
            var cells = row.Split('|');
            yield return new BackupFile(cells[0], rules.Versioned ? Version(cells[1]) : null);
        }
    }

    public async IAsyncEnumerable<string> ListDeletedAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var key in await database.QueryAsync(Deleted))
        {
            yield return key;
        }
    }

    public async Task<BackupFileContent?> OpenAsync(string key, CancellationToken cancellationToken)
    {
        var rows = await database.QueryAsync(Find, ("$key", key));
        if (rows.Count == 0)
        {
            return null;
        }

        var cells = rows[0].Split('|');
        try
        {
            return new BackupFileContent(
                File.OpenRead(Path.Combine(folders.Files, key)), cells[1], rules.Versioned ? Version(cells[0]) : null);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public async Task SaveAsync(string key, string contentType, byte[] content)
    {
        using var bytes = new MemoryStream(content);
        await SaveAsync(key, contentType, bytes);
    }

    // Written beside the files and renamed into place, so that a backup never reads half a file. The file is in place
    // before its row says so: a version is never ahead of the bytes.
    public async Task SaveAsync(string key, string contentType, Stream content)
    {
        var path = Path.Combine(folders.Files, key);
        var incoming = Path.Combine(folders.Incoming, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folders.Incoming);
        await using (var file = File.Create(incoming))
        {
            await content.CopyToAsync(file);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Move(incoming, path, overwrite: true);
        await database.TransactAsync(Save, ("$key", key), ("$type", contentType), ("$now", clock.GetUtcNow().UtcTicks));
    }

    public async Task DeleteAsync(string key)
    {
        await database.TransactAsync(Delete, ("$key", key));
        File.Delete(Path.Combine(folders.Files, key));
    }

    private static string Version(string ticks) => long.Parse(ticks, CultureInfo.InvariantCulture).ToString("D19", CultureInfo.InvariantCulture);
}
