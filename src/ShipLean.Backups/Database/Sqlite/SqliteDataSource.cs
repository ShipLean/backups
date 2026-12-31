namespace ShipLean.Backups;

// A data source may be a path or a "file:" URI, whose parameters win over the connection string's.
internal static class SqliteDataSource
{
    public static bool IsInMemory(string dataSource)
    {
        if (!IsUri(dataSource))
        {
            return dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase);
        }

        var parts = dataSource.Split('?', 2);
        var path = parts[0]["file:".Length..].Trim('/');
        return path.Length == 0 || path.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            || Parameters(parts).Contains("mode=memory", StringComparer.OrdinalIgnoreCase);
    }

    public static string WithoutCache(string dataSource)
    {
        if (!IsUri(dataSource))
        {
            return dataSource;
        }

        var parts = dataSource.Split('?', 2);
        var kept = Parameters(parts).Where(parameter => !parameter.StartsWith("cache=", StringComparison.OrdinalIgnoreCase));
        return $"{parts[0]}?{string.Join('&', kept)}";
    }

    private static bool IsUri(string dataSource) => dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase);

    private static string[] Parameters(string[] parts) =>
        parts.Length == 1 ? [] : parts[1].Split('&', StringSplitOptions.RemoveEmptyEntries);
}
