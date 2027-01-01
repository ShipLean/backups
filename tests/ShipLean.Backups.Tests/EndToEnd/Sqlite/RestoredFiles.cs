namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// The app's side of restore-blobs: the bytes go into a folder. Content is read to its end without Length or seeking.
public sealed class RestoredFiles(string folder) : IBackupFileTarget
{
    private readonly Dictionary<string, string> _contentTypes = new(StringComparer.Ordinal);

    // What the folder holds: every key with its content type and bytes.
    public async Task<IReadOnlyDictionary<string, string>> ContentsAsync()
    {
        var contents = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, contentType) in _contentTypes)
        {
            contents[key] = NotesApp.Describe(contentType, await File.ReadAllBytesAsync(Path.Combine(folder, key)));
        }

        // Nothing may be in the folder that was never put there under a key.
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count().ShouldBe(contents.Count);
        return contents;
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => Task.FromResult(File.Exists(Path.Combine(folder, key)));

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var file = File.Create(path))
        {
            await content.CopyToAsync(file, cancellationToken);
        }

        _contentTypes[key] = contentType;
    }
}
