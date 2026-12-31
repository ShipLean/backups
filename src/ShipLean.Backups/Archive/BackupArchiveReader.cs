using System.Formats.Tar;
using System.Runtime.CompilerServices;

namespace ShipLean.Backups;

// Reads what BackupArchiveWriter wrote, once, from where input stands. Input is left open and needn't seek. Anything the
// writer can't have written is refused with InvalidDataException: a name that leaves its folder (".." or a leading "/"),
// a backslash, a link or any other kind of entry than a file, and an unknown top folder.
public sealed class BackupArchiveReader(Stream input)
{
    public async IAsyncEnumerable<BackupArchiveEntry> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var tar = new TarReader(input, leaveOpen: true);
        while (await tar.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
        {
            yield return From(entry);
        }
    }

    // Reads the whole archive and throws if any entry is bad, for a caller that must write nothing from a damaged one.
    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        await foreach (var entry in ReadAsync(cancellationToken))
        {
            await entry.Content.CopyToAsync(Stream.Null, cancellationToken);
        }
    }

    private static BackupArchiveEntry From(TarEntry entry)
    {
        if (entry.EntryType != TarEntryType.RegularFile || entry is not PaxTarEntry pax)
        {
            throw Refuse(entry.Name, "is not a file");
        }

        if (!BackupFileKey.IsPath(pax.Name))
        {
            throw Refuse(pax.Name, "is not a relative path");
        }

        var content = pax.DataStream ?? Stream.Null;
        if (Below(pax.Name, BackupArchiveWriter.FilesPrefix) is { } key)
        {
            return BackupFileKey.IsValid(key) && pax.ExtendedAttributes.TryGetValue(BackupArchiveWriter.ContentTypeAttribute, out var contentType)
                ? new BackupArchiveEntry(BackupArchiveEntryKind.File, key, contentType, content)
                : throw Refuse(pax.Name, "is not a file key with a content type");
        }

        if (Below(pax.Name, BackupArchiveWriter.FoldersPrefix) is { } path && path.Contains('/', StringComparison.Ordinal))
        {
            return new BackupArchiveEntry(BackupArchiveEntryKind.FolderFile, path, null, content);
        }

        return pax.Name.StartsWith(BackupArchiveWriter.DatabaseName, StringComparison.Ordinal) && !pax.Name.Contains('/', StringComparison.Ordinal)
            ? new BackupArchiveEntry(BackupArchiveEntryKind.Database, pax.Name, null, content)
            : throw Refuse(pax.Name, "is not in a known folder");
    }

    private static string? Below(string name, string folder) =>
        name.StartsWith(folder, StringComparison.Ordinal) ? name[folder.Length..] : null;

    private static InvalidDataException Refuse(string name, string why) => new($"The archive entry '{name}' {why}.");
}
