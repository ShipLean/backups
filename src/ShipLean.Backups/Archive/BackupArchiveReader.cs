using System.Formats.Tar;
using System.Runtime.CompilerServices;

namespace ShipLean.Backups;

// Reads what BackupArchiveWriter wrote, once, from where input stands. Input is left open and needn't seek. Anything the
// writer can't have written is refused with InvalidDataException: a name that leaves its folder (".." or a leading "/"),
// a backslash, a link or any other kind of entry than a file, an unknown top folder, a name used twice and a second
// database. So is an archive cut short, where that shows.
//
// Don't count on this to prove an archive whole. A tar holds no list of its entries, so one that lacks its last entries
// can't be told from a whole one, and a cut exactly between two entries only shows through how TarReader happens to read
// a stream. The caller must decrypt the whole object, so that the cipher proves nothing is missing, before it trusts the
// archive.
public sealed class BackupArchiveReader(Stream input)
{
    public async IAsyncEnumerable<BackupArchiveEntry> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var guard = new TarLengthGuardStream(input);
        await using var tar = new TarReader(guard, leaveOpen: true);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var hasDatabase = false;
        while (await NextAsync(tar, cancellationToken) is { } tarEntry)
        {
            var entry = From(tarEntry);
            if (!names.Add(tarEntry.Name))
            {
                throw Refuse(tarEntry.Name, "is in the archive twice");
            }

            if (entry.Kind == BackupArchiveEntryKind.Database)
            {
                if (hasDatabase)
                {
                    throw Refuse(tarEntry.Name, "is a second database");
                }

                hasDatabase = true;
            }

            yield return entry;
        }
    }

    // Reads the whole archive and throws if any entry is bad, for a caller that must write nothing from a damaged one. It
    // can't prove that no entry is missing, such as after a cut exactly between two: decrypt the whole object first.
    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        await foreach (var entry in ReadAsync(cancellationToken))
        {
            await entry.Content.CopyToAsync(Stream.Null, cancellationToken);
        }
    }

    private static async Task<TarEntry?> NextAsync(TarReader tar, CancellationToken cancellationToken)
    {
        try
        {
            return await tar.GetNextEntryAsync(copyData: false, cancellationToken);
        }
        catch (EndOfStreamException exception)
        {
            throw Cut(exception);
        }
    }

    private static InvalidDataException Cut(Exception? inner = null) => new("The archive is cut short.", inner);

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

        var content = pax.DataStream is { } data ? new ExactLengthStream(data, data.Length, () => Cut()) : Stream.Null;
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

        return Below(pax.Name, BackupArchiveWriter.DatabaseName) is { Length: > 0 } extension && !extension.Contains('/', StringComparison.Ordinal)
            ? new BackupArchiveEntry(BackupArchiveEntryKind.Database, pax.Name, null, content)
            : throw Refuse(pax.Name, "is not in a known folder");
    }

    private static string? Below(string name, string folder) =>
        name.StartsWith(folder, StringComparison.Ordinal) ? name[folder.Length..] : null;

    private static InvalidDataException Refuse(string name, string why) => new($"The archive entry '{name}' {why}.");
}
