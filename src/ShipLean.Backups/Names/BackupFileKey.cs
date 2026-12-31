namespace ShipLean.Backups;

// The rules for what names one copied file. A key is a relative, slash-separated path with no empty, "." or ".." segment,
// no backslash or NUL, and no ".tmp" ending (stores on local disk use it for their temporary files). A version is 1 to 32
// characters of [0-9A-Za-z].
public static class BackupFileKey
{
    public const string TempSuffix = ".tmp";
    public const int MaxVersionLength = 32;

    // A key's rules without the one about ".tmp": what any path inside a backup must keep.
    public static bool IsPath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && !path.Contains('\\', StringComparison.Ordinal)
        && !path.Contains('\0', StringComparison.Ordinal)
        && !path.Split('/').Any(segment => segment is "" or "." or "..");

    public static bool IsValid(string? key) => IsPath(key) && !key!.EndsWith(TempSuffix, StringComparison.Ordinal);

    public static bool IsVersion(string? version) =>
        version is { Length: > 0 and <= MaxVersionLength } && version.All(char.IsAsciiLetterOrDigit);

    public static void Check(string key)
    {
        if (!IsValid(key))
        {
            throw new ArgumentException($"'{key}' is not a valid file key.", nameof(key));
        }
    }

    // The key and, when there is one, the version.
    public static void Check(BackupFile file)
    {
        Check(file.Key);
        if (file.Version is not null && !IsVersion(file.Version))
        {
            throw new ArgumentException($"'{file.Version}' is not a valid file version.", nameof(file));
        }
    }
}
