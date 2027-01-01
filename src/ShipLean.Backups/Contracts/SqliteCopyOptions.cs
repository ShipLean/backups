namespace ShipLean.Backups;

public sealed record SqliteCopyOptions
{
    public IReadOnlyList<string> ExcludeRowsOf { get; init; } = [];
}
