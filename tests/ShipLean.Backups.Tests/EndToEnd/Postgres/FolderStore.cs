namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// The store restore-blobs puts into: a folder, with each file's content type beside it.
public sealed class FolderStore(string root) : IBackupFileTarget
{
    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => Task.FromResult(File.Exists(Data(key)));

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Data(key))!);
        await using (var file = File.Create(Data(key)))
        {
            await content.CopyToAsync(file, cancellationToken);
        }

        await File.WriteAllTextAsync(Data(key) + ".type", contentType, cancellationToken);
    }

    // Every file as key, content type and hash.
    public IReadOnlyList<string> Contents() =>
        !Directory.Exists(root)
            ? []
            : Directory.EnumerateFiles(root, "*.data", SearchOption.AllDirectories)
                .Select(path => FileLine.Of(
                    Path.GetRelativePath(root, path)[..^".data".Length], File.ReadAllText(path + ".type"), File.ReadAllBytes(path)))
                .Order(StringComparer.Ordinal)
                .ToList();

    private string Data(string key) => Path.Combine(root, key + ".data");
}
