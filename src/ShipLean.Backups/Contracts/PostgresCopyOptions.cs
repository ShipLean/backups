namespace ShipLean.Backups;

// ---------- C10 Registration. AddBackups registers everything that has a default; each Use method adds the app's part.
public sealed record PostgresCopyOptions
{
    // Tables whose rows are left out of the dump, as schema.table.
    public IReadOnlyList<string> ExcludeRowsOf { get; init; } = [];
}
