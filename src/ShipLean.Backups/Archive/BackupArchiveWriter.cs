using System.Buffers;
using System.Formats.Tar;
using System.Text;

namespace ShipLean.Backups;

// The tar archive (PAX) of one run: database.<extension>, then folders/<name>/<relative path>, then files/<key> with the
// content type in a PAX attribute. Output needn't seek, but every content stream must: a tar header holds the size. That
// size is taken when an entry starts: what a file gains while it is copied is left out, and one that ends early throws
// IOException. After any failure while copying the archive is unusable, and every later Add throws. What the reader would refuse or couldn't read back is refused here,
// with ArgumentException. Disposing writes the end and leaves output open.
public sealed class BackupArchiveWriter(Stream output) : IAsyncDisposable
{
    public const string DatabaseName = "database.";
    public const string FoldersPrefix = "folders/";
    public const string FilesPrefix = "files/";
    public const string ContentTypeAttribute = "BACKUP.contentType";

    // A name and its content type together, in UTF-8. Far below what the reader accepts.
    public const int MaxEntryTextBytes = 64 * 1024;

    private readonly TarWriter _tar = new(output, TarEntryFormat.Pax, leaveOpen: true);
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private bool _hasDatabase;
    private bool _broken;

    public Task AddDatabaseAsync(string extension, Stream content, CancellationToken cancellationToken = default)
    {
        CheckSegment(extension, nameof(extension));
        if (_hasDatabase)
        {
            throw new ArgumentException("An archive holds one database.", nameof(extension));
        }

        var added = AddAsync(DatabaseName + extension, content, null, cancellationToken);
        _hasDatabase = true;
        return added;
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

    // TarReader can't read back a line feed in an extended attribute, and half a surrogate pair comes back as another
    // character. Every other character round-trips.
    private static bool CanBeStored(string text)
    {
        for (var rest = text.AsSpan(); !rest.IsEmpty;)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var used) != OperationStatus.Done || rune.Value == '\n')
            {
                return false;
            }

            rest = rest[used..];
        }

        return true;
    }

    private Task AddAsync(string name, Stream content, string? contentType, CancellationToken cancellationToken)
    {
        if (_broken)
        {
            throw new InvalidOperationException("An earlier file failed while it was copied, so nothing more can be added to this archive.");
        }

        if (!content.CanSeek)
        {
            throw new ArgumentException("The content must be seekable, since a tar header holds its size.", nameof(content));
        }

        if (!CanBeStored(name))
        {
            throw new ArgumentException($"'{name}' holds a line feed or a broken character, which an archive can't store.", nameof(name));
        }

        if (contentType is not null && !CanBeStored(contentType))
        {
            throw new ArgumentException(
                $"The content type of '{name}' holds a line feed or a broken character, which an archive can't store.", nameof(contentType));
        }

        if (Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(contentType ?? "") > MaxEntryTextBytes)
        {
            throw new ArgumentException($"The name and content type of '{name}' are over {MaxEntryTextBytes} bytes.", nameof(name));
        }

        if (!_names.Add(name))
        {
            throw new ArgumentException($"'{name}' is already in the archive.", nameof(name));
        }

        var attributes = new Dictionary<string, string>();
        if (contentType is not null)
        {
            attributes[ContentTypeAttribute] = contentType;
        }

        var length = Math.Max(0, content.Length - content.Position);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name, attributes)
        {
            DataStream = new ExactLengthStream(
                content, length, () => new IOException($"'{name}' ended before its {length} bytes: it changed while it was copied.")),
            // What someone unpacks by hand holds a plain database and keys.
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        return WriteAsync(entry, cancellationToken);
    }

    // Half an entry is in the output once a copy fails, and what came after it couldn't be read back.
    private async Task WriteAsync(PaxTarEntry entry, CancellationToken cancellationToken)
    {
        _broken = true;
        await _tar.WriteEntryAsync(entry, cancellationToken);
        _broken = false;
    }
}
