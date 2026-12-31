using System.Globalization;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// The app's files: the bytes in a folder, their names and content types in the database.
public sealed class NotesFiles(NotesDatabase database, NotesFolders folders, BackupFileRules rules) : IBackupFileSource
{
    private const string List = "SELECT key, version FROM files ORDER BY key";
    private const string Deleted = "SELECT key FROM deleted_files ORDER BY key";
    private const string Find = "SELECT version, content_type FROM files WHERE key = $key";
    private const string Save =
        "INSERT INTO files (key, version, content_type) VALUES ($key, 1, $type) "
        + "ON CONFLICT (key) DO UPDATE SET version = version + 1, content_type = $type";
    private const string Remove = "DELETE FROM files WHERE key = $key";
    private const string Forget = "INSERT INTO deleted_files (key) VALUES ($key)";

    public BackupFileRules Rules => rules;

    public async IAsyncEnumerable<BackupFile> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var row in await database.QueryAsync(List))
        {
            var cells = row.Split('|');
            yield return new BackupFile(cells[0], rules.Versioned ? Version(cells[1]) : null);
        }
    }

    public async IAsyncEnumerable<string> ListDeletedAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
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
        return new BackupFileContent(
            File.OpenRead(Path.Combine(folders.Files, key)), cells[1], rules.Versioned ? Version(cells[0]) : null);
    }

    public async Task SaveAsync(string key, string contentType, byte[] content)
    {
        var path = Path.Combine(folders.Files, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content);
        await database.ExecuteAsync(Save, ("$key", key), ("$type", contentType));
    }

    public async Task DeleteAsync(string key)
    {
        await database.ExecuteAsync(Remove, ("$key", key));
        await database.ExecuteAsync(Forget, ("$key", key));
        File.Delete(Path.Combine(folders.Files, key));
    }

    private static string Version(string number) => long.Parse(number, CultureInfo.InvariantCulture).ToString("D10", CultureInfo.InvariantCulture);
}
