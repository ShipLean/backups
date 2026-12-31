namespace ShipLean.Backups.Cli;

// One downloaded object, and what the folders it lies in say about it, before it is read. Key is null when they don't
// look like the destination's (attachments/g<generation>/<key>.slbk or versioned/g<generation>/<version>/<key>.slbk);
// Version is null and Generation 0 then too.
internal sealed record RestoreCopy(string Path, string? Key, string? Version, int Generation)
{
    public static RestoreCopy From(string path)
    {
        var full = Slashed(path);
        for (var slash = full.Length - 1; slash >= 0; slash--)
        {
            if (full[slash] == '/' && BackupObjectNames.TryParseFile(full[..(slash + 1)], full, out var generation, out var key, out var version))
            {
                return new RestoreCopy(path, key, version, generation);
            }
        }

        return new RestoreCopy(path, null, null, 0);
    }

    // One of the app's own database dumps, where the destination keeps it. An archive isn't one: it holds files too.
    // Nor is a file whose own key looks like a dump's.
    public static bool IsDatabase(BackupObjectNames names, string path)
    {
        var full = Slashed(path);
        var file = full.LastIndexOf('/') + 1;
        var folder = full.LastIndexOf("/database/", StringComparison.Ordinal) + 1;
        return folder > 0
            && folder + "database/".Length == file
            && !full.EndsWith($".tar{CliFiles.Suffix}", StringComparison.Ordinal)
            && names.TryParseRun(full[..folder], full, out _)
            && From(path).Key is null;
    }

    // The newest copy of a key first: a later version, any version before none, then a later generation.
    public static IReadOnlyList<RestoreCopy> NewestFirst(IReadOnlyList<string> paths)
        => paths.Select(From)
            .OrderByDescending(copy => copy.Version, StringComparer.Ordinal)
            .ThenByDescending(copy => copy.Generation)
            .ThenBy(copy => copy.Path, StringComparer.Ordinal)
            .ToList();

    private static string Slashed(string path) => System.IO.Path.GetFullPath(path).Replace(System.IO.Path.DirectorySeparatorChar, '/');
}
