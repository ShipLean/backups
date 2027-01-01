namespace ShipLean.Backups;

// The copies the run knows the bucket holds, in the generations its rules count, and no more about them than those rules
// need: a bucket can hold a great many. Without versions that is their names. With versions it is each key's versions,
// from which a name is written again when a copy has to go.
internal sealed class HeldCopies(string prefix, bool versioned)
{
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly HashSet<int> _generations = [];
    private readonly Dictionary<string, List<(int Generation, string Version)>> _versions = new(StringComparer.Ordinal);

    // What this run uploaded of versioned files.
    private readonly Dictionary<string, string> _uploaded = new(StringComparer.Ordinal);

    public void Add(ListedCopy copy)
    {
        _generations.Add(copy.Generation);
        if (!versioned)
        {
            _names.Add(copy.ObjectKey);
            return;
        }

        if (!_versions.TryGetValue(copy.Key, out var versions))
        {
            versions = [];
            _versions.Add(copy.Key, versions);
        }

        versions.Add((copy.Generation, copy.Version!));
    }

    public void AddUploaded(int generation, BackupFile file)
    {
        Add(new ListedCopy(BackupObjectNames.File(prefix, generation, file), generation, file.Key, file.Version));
        if (file.Version is not null)
        {
            _uploaded[file.Key] = file.Version;
        }
    }

    // Whether there is nothing to copy. A source that lists a key twice may list the older version after this run has
    // uploaded the newer one.
    public bool Holds(BackupFile file)
    {
        if (!versioned)
        {
            return _generations.Any(generation => _names.Contains(BackupObjectNames.File(prefix, generation, file)));
        }

        return (_uploaded.TryGetValue(file.Key, out var uploaded) && string.CompareOrdinal(file.Version, uploaded) <= 0)
            || (_versions.TryGetValue(file.Key, out var versions)
                && versions.Exists(held => string.Equals(held.Version, file.Version, StringComparison.Ordinal)));
    }

    // The names of the key's copies with an older version than this one.
    public IEnumerable<string> OlderThan(string key, string version) =>
        _versions.TryGetValue(key, out var versions)
            ? versions.Where(held => string.CompareOrdinal(held.Version, version) < 0).Select(held => Name(key, held)).ToList()
            : [];

    // The names of all of the key's copies. A key that no copy can have has none.
    public IEnumerable<string> Of(string key)
    {
        if (!BackupFileKey.IsValid(key))
        {
            return [];
        }

        if (versioned)
        {
            return _versions.TryGetValue(key, out var versions) ? versions.Select(held => Name(key, held)) : [];
        }

        return _generations
            .Select(generation => BackupObjectNames.File(prefix, generation, new BackupFile(key)))
            .Where(_names.Contains);
    }

    private string Name(string key, (int Generation, string Version) held) =>
        BackupObjectNames.File(prefix, held.Generation, new BackupFile(key, held.Version));
}
