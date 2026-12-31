using System.Formats.Tar;

namespace ShipLean.Backups;

// The tar archive (PAX) of one run: database.<extension>, then folders/<name>/<relative path>, then files/<key> with the
// content type in a PAX attribute. Output needn't seek, but every content stream must: a tar header holds the size. A
// name the reader would refuse is refused here, with ArgumentException. Disposing writes the end and leaves output open.
public sealed class BackupArchiveWriter(Stream output) : IAsyncDisposable
{
    public const string DatabaseName = "database.";
    public const string FoldersPrefix = "folders/";
    public const string FilesPrefix = "files/";
    public const string ContentTypeAttribute = "BACKUP.contentType";

    private readonly TarWriter _tar = new(output, TarEntryFormat.Pax, leaveOpen: true);

    public Task AddDatabaseAsync(string extension, Stream content, CancellationToken cancellationToken = default)
    {
        CheckSegment(extension, nameof(extension));
        return AddAsync(DatabaseName + extension, content, null, cancellationToken);
    }

    // relativePath uses "/", whatever the system.
    public Task AddFolderFileAsync(string folderName, string relativePath, Stream content, CancellationToken cancellationToken = default)
    {
        CheckSegment(folderName, nameof(folderName));
        if (!BackupFileKey.IsPath(relativePath))
        {
            throw new ArgumentException($"'{relativePath}' is not a relative path.", nameof(relativePath));
        }

        return AddAsync($"{FoldersPrefix}{folderName}/{relativePath}", content, null, cancellationToken);
    }

    public Task AddFileAsync(string key, string contentType, Stream content, CancellationToken cancellationToken = default)
    {
        BackupFileKey.Check(key);
        ArgumentNullException.ThrowIfNull(contentType);
        return AddAsync(FilesPrefix + key, content, contentType, cancellationToken);
    }

    public ValueTask DisposeAsync() => _tar.DisposeAsync();

    private static void CheckSegment(string name, string parameter)
    {
        if (!BackupFileKey.IsPath(name) || name.Contains('/', StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{name}' can't be part of a file name.", parameter);
        }
    }

    private Task AddAsync(string name, Stream content, string? contentType, CancellationToken cancellationToken)
    {
        if (!content.CanSeek)
        {
            throw new ArgumentException("The content must be seekable, since a tar header holds its size.", nameof(content));
        }

        var attributes = new Dictionary<string, string>();
        if (contentType is not null)
        {
            attributes[ContentTypeAttribute] = contentType;
        }

        var entry = new PaxTarEntry(TarEntryType.RegularFile, name, attributes)
        {
            DataStream = content,
            // What someone unpacks by hand holds a plain database and keys.
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        return _tar.WriteEntryAsync(entry, cancellationToken);
    }
}
