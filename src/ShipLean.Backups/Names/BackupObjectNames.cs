using System.Globalization;
using System.Text.RegularExpressions;

namespace ShipLean.Backups;

// The object keys a backup writes, the bucket layout the runbook and restore rely on. Prefix is the destination's
// prefix exactly as configured (empty, or ending in "/"), put in front unchanged. Every key carries the passphrase
// generation that encrypted it.
public sealed partial class BackupObjectNames(BackupsOptions options)
{
    private const string Suffix = ".slbk";
    private const string TimeFormat = "yyyyMMdd'T'HHmmss'Z'";

    // <prefix>database/<product>-<yyyyMMddTHHmmssZ>-<last 8 hex of the run id>-g<generation>.<extension>.slbk, startedAt
    // in UTC. Run ids are version 7 GUIDs, whose first 8 hex are the clock and repeat for about a minute; the last 8 are
    // random, so two runs started in the same second still get different keys.
    public string Run(string prefix, DateTimeOffset startedAt, Guid runId, int generation, string extension)
    {
        if (!ExtensionName().IsMatch(extension))
        {
            throw new ArgumentException("An extension may only hold lowercase letters and digits.", nameof(extension));
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{RunPrefix(prefix)}{options.Product}-{startedAt.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture)}-{runId.ToString("N")[^8..]}-g{generation}.{extension}{Suffix}");
    }

    // <prefix>database/, the folder every run object lives in.
    public static string RunPrefix(string prefix) => $"{prefix}database/";

    // False for anything Run didn't write for this product.
    public bool TryParseRun(string prefix, string objectKey, out int generation)
    {
        generation = 0;
        var start = $"{RunPrefix(prefix)}{options.Product}-";
        if (!objectKey.StartsWith(start, StringComparison.Ordinal))
        {
            return false;
        }

        var match = RunRest().Match(objectKey[start.Length..]);
        return match.Success
            && DateTime.TryParseExact(
                match.Groups["time"].Value, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            && TryParseGeneration(match.Groups["generation"].Value, out generation);
    }

    // <prefix>attachments/ or, for a versioned source, <prefix>versioned/: a folder of its own, so that no key can look
    // like a version. Each generation has a folder g<generation>/ under it.
    public static string FilePrefix(string prefix, bool versioned) => $"{prefix}{(versioned ? "versioned" : "attachments")}/";

    // <prefix>attachments/g<generation>/<key>.slbk, or <prefix>versioned/g<generation>/<version>/<key>.slbk
    public static string File(string prefix, int generation, BackupFile file)
    {
        BackupFileKey.Check(file);
        var folder = string.Create(CultureInfo.InvariantCulture, $"{FilePrefix(prefix, file.Version is not null)}g{generation}/");
        return file.Version is null ? $"{folder}{file.Key}{Suffix}" : $"{folder}{file.Version}/{file.Key}{Suffix}";
    }

    // Reads back what File wrote, of either layout. Version is null for the unversioned one.
    public static bool TryParseFile(string prefix, string objectKey, out int generation, out string key, out string? version) =>
        TryParseFileIn(FilePrefix(prefix, versioned: false), false, objectKey, out generation, out key, out version)
        || TryParseFileIn(FilePrefix(prefix, versioned: true), true, objectKey, out generation, out key, out version);

    private static bool TryParseFileIn(
        string folder, bool versioned, string objectKey, out int generation, out string key, out string? version)
    {
        generation = 0;
        key = "";
        version = null;
        if (!objectKey.StartsWith($"{folder}g", StringComparison.Ordinal) || !objectKey.EndsWith(Suffix, StringComparison.Ordinal))
        {
            return false;
        }

        // generation[/version]/key, where the key may hold more slashes.
        var parts = objectKey[(folder.Length + 1)..^Suffix.Length].Split('/', versioned ? 3 : 2);
        if (parts.Length != (versioned ? 3 : 2)
            || !TryParseGeneration(parts[0], out var parsed)
            || (versioned && !BackupFileKey.IsVersion(parts[1]))
            || !BackupFileKey.IsValid(parts[^1]))
        {
            return false;
        }

        generation = parsed;
        key = parts[^1];
        version = versioned ? parts[1] : null;
        return true;
    }

    // Only as written: int.TryParse alone also takes "007", and NULs after the digits.
    private static bool TryParseGeneration(string text, out int generation)
    {
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out generation)
            && text == generation.ToString(CultureInfo.InvariantCulture))
        {
            return true;
        }

        generation = 0;
        return false;
    }

    [GeneratedRegex(@"^[a-z0-9]+\z", RegexOptions.None, 1000)]
    private static partial Regex ExtensionName();

    [GeneratedRegex(@"^(?<time>[0-9]{8}T[0-9]{6}Z)-[0-9a-f]{8}-g(?<generation>[0-9]+)\.[a-z0-9]+\.slbk\z", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex RunRest();
}
