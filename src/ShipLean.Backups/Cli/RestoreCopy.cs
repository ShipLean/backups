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

    // What a run of the app stored, a dump or an archive, where the destination keeps it. A file whose own key looks like
    // one isn't.
    public static bool IsRun(BackupObjectNames names, string path)
    {
        var full = Slashed(path);
        var file = full.LastIndexOf('/') + 1;
        var folder = full.LastIndexOf("/database/", StringComparison.Ordinal) + 1;
        return folder > 0
            && folder + "database/".Length == file
            && names.TryParseRun(full[..folder], full, out _)
            && From(path).Key is null;
    }

    // Names of runs start with the product and the time, so the newest sorts last.
    public static string? NewestRun(IEnumerable<string> runs) => runs.MaxBy(System.IO.Path.GetFileName, StringComparer.Ordinal);

    // The newest copy of a key first: a later version, any version before none, then a later generation.
    public static IReadOnlyList<RestoreCopy> NewestFirst(IReadOnlyList<string> paths)
        => paths.Select(From)
            .OrderByDescending(copy => copy.Version, StringComparer.Ordinal)
            .ThenByDescending(copy => copy.Generation)
            .ThenBy(copy => copy.Path, StringComparer.Ordinal)
            .ToList();

    private static string Slashed(string path) => System.IO.Path.GetFullPath(path).Replace(System.IO.Path.DirectorySeparatorChar, '/');
}
