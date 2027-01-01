using System.Text.RegularExpressions;
using Amazon;

namespace ShipLean.Backups.Rules;

// What a save or a connection test may send, checked before anything is read or written. The first error is the one an
// app shows, and no message repeats the value (an endpoint URL may hold a password). Only the app knows the saved
// settings, so it decides first what a value that was left out means:
// - Destination throws ArgumentNullException when the destination, or the block its provider names, is null.
// - Passphrase refuses null. Call it only for a new passphrase, not when the saved one is kept.
// - A null SecretKey is accepted, for the app to fill from its saved settings.
public sealed partial class BackupSettingsRules(IBackupCron schedule)
{
    public const string ProviderField = "provider";
    public const string BucketField = "bucket";
    public const string RegionField = "region";
    public const string EndpointUrlField = "endpointUrl";
    public const string PrefixField = "prefix";
    public const string AccessKeyIdField = "accessKeyId";
    public const string SecretKeyField = "secretKey";
    public const string FolderPathField = "folderPath";
    public const string CronField = "cron";
    public const string KeepCountField = "keepCount";
    public const string PassphraseField = "passphrase";

    public const int MinKeepCount = 1;
    public const int MaxKeepCount = 365;
    public const int MinPassphrase = 12;
    public const int MaxPassphrase = 256;

    private const int MAX_PREFIX = 256;
    private const int MAX_KEY = 256;

    private static readonly string[] BucketPrefixes = ["xn--", "sthree-", "amzn-s3-demo-"];
    private static readonly string[] BucketSuffixes = ["-s3alias", "--ol-s3", ".mrap", "--x-s3", "--table-s3"];
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    // The destination trimmed and normalised, holding only the settings that its provider names. For S3, a blank endpoint
    // or access key ID is null and a non-empty prefix ends in "/"; SecretKey stays as sent. A folder path is the full
    // path with no trailing separator.
    public static BackupRuleResult<BackupDestinationConfig> Destination(BackupDestinationConfig destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return destination.Provider switch
        {
            BackupDestinationConfig.S3Provider => S3(destination.S3),
            BackupDestinationConfig.FolderProvider => Folder(destination.Folder),
            _ => Refuse<BackupDestinationConfig>("Choose a supported destination.", ProviderField),
        };
    }

    public BackupRuleResult<string> Cron(string? cron)
    {
        var expression = cron?.Trim();
        if (expression is null)
        {
            return Refuse<string>(BackupCron.WrongFieldsError, CronField);
        }
        return schedule.Validate(expression) is { } error ? Refuse<string>(error, CronField) : Accept(expression);
    }

    public static BackupRuleResult<int> KeepCount(int keepCount) => keepCount is < MinKeepCount or > MaxKeepCount
        ? Refuse<int>($"Keep between {MinKeepCount} and {MaxKeepCount} backups.", KeepCountField)
        : Accept(keepCount);

    // A new passphrase as typed (never trimmed: spaces count). Null is refused, so don't call it to keep the saved one.
    public static BackupRuleResult<string> Passphrase(string? passphrase)
    {
        if (passphrase is null)
        {
            return Refuse<string>("Set a passphrase: every backup is encrypted with it.", PassphraseField);
        }
        return passphrase.Length is < MinPassphrase or > MaxPassphrase || string.IsNullOrWhiteSpace(passphrase)
            ? Refuse<string>($"The passphrase must be {MinPassphrase} to {MaxPassphrase} characters.", PassphraseField)
            : Accept(passphrase);
    }

    private static BackupRuleResult<BackupDestinationConfig> S3(S3DestinationConfig? s3)
    {
        ArgumentNullException.ThrowIfNull(s3);
        var bucket = Bucket(s3.Bucket);
        if (bucket.Error is not null)
        {
            return new(null, bucket.Error);
        }
        var endpoint = Endpoint(s3.EndpointUrl);
        if (endpoint.Error is not null)
        {
            return new(null, endpoint.Error);
        }
        var region = Region(s3.Region, endpoint.Value);
        if (region.Error is not null)
        {
            return new(null, region.Error);
        }
        var prefix = Prefix(s3.Prefix);
        if (prefix.Error is not null)
        {
            return new(null, prefix.Error);
        }
        var accessKeyId = Blank(s3.AccessKeyId);
        if (Keys(accessKeyId, s3.SecretKey) is { } keyError)
        {
            return new(null, keyError);
        }
        var normalised = new S3DestinationConfig(
            region.Value!, endpoint.Value, bucket.Value!, prefix.Value!, s3.ForcePathStyle, accessKeyId, s3.SecretKey);
        return Accept(new BackupDestinationConfig(BackupDestinationConfig.S3Provider, normalised));
    }

    // A null secret is one the app may still fill from its saved settings, so it is not an error here.
    private static BackupSettingsError? Keys(string? accessKeyId, string? secretKey)
    {
        if (accessKeyId is not null && !IsOneLine(accessKeyId))
        {
            return new(AccessKeyIdField, $"The access key ID must be one line of at most {MAX_KEY} characters with no spaces.");
        }
        if (secretKey is { Length: 0 } && accessKeyId is not null)
        {
            return new(AccessKeyIdField, "Remove the access key ID too: with no keys, the AWS default credential chain is used.");
        }
        if (secretKey is not { Length: > 0 })
        {
            return null;
        }
        if (!IsOneLine(secretKey))
        {
            return new(SecretKeyField, $"The secret key must be one line of at most {MAX_KEY} characters with no spaces.");
        }
        return accessKeyId is null ? new(AccessKeyIdField, "Enter the access key ID that goes with this secret key.") : null;
    }

    // S3 bucket naming rules: 3-63 lowercase letters, digits, dots and hyphens, starting and ending with a letter or
    // digit, no "..", not an IP address, and none of the reserved prefixes and suffixes.
    private static BackupRuleResult<string> Bucket(string? value)
    {
        var bucket = value?.Trim() ?? string.Empty;
        if (bucket.Length == 0)
        {
            return Refuse<string>("Enter the bucket name.", BucketField);
        }
        if (!BucketPattern().IsMatch(bucket)
            || bucket.Contains("..", StringComparison.Ordinal)
            || IpPattern().IsMatch(bucket)
            || BucketPrefixes.Any(p => bucket.StartsWith(p, StringComparison.Ordinal))
            || BucketSuffixes.Any(s => bucket.EndsWith(s, StringComparison.Ordinal)))
        {
            return Refuse<string>(
                "A bucket name is 3 to 63 lowercase letters, digits, dots and hyphens, and starts and ends with a letter or digit.",
                BucketField);
        }
        return Accept(bucket);
    }

    // Absolute http or https, with no user info, query or fragment. http and private addresses are allowed.
    private static BackupRuleResult<string> Endpoint(string? value)
    {
        var text = Blank(value);
        if (text is null)
        {
            return new(null, null);
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.Host.Length == 0)
        {
            return Refuse<string>("The endpoint must be an absolute http or https address.", EndpointUrlField);
        }
        if (uri.UserInfo.Length > 0 || text.Contains('@', StringComparison.Ordinal))
        {
            return Refuse<string>("Put the keys in the key fields, not in the endpoint address.", EndpointUrlField);
        }
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || text.Contains('?', StringComparison.Ordinal) || text.Contains('#', StringComparison.Ordinal))
        {
            return Refuse<string>("The endpoint address can't have a query or fragment.", EndpointUrlField);
        }
        // "https://ceph:7480/" and "https://ceph:7480" are one destination (and one destination id).
        return Accept(text.TrimEnd('/'));
    }

    // Amazon S3 itself takes a region from the AWS list; an S3-compatible endpoint takes a free-text signing region.
    private static BackupRuleResult<string> Region(string? value, string? endpoint)
    {
        var region = value?.Trim() ?? string.Empty;
        if (endpoint is null)
        {
            return RegionEndpoint.EnumerableAllRegions.Any(r => string.Equals(r.SystemName, region, StringComparison.Ordinal))
                ? Accept(region)
                : Refuse<string>("Choose an AWS region, or enter the endpoint of an S3-compatible store.", RegionField);
        }
        return SigningRegionPattern().IsMatch(region)
            ? Accept(region)
            : Refuse<string>("Enter the signing region the endpoint expects (often us-east-1): letters, digits, hyphens and underscores.", RegionField);
    }

    private static BackupRuleResult<string> Prefix(string? value)
    {
        var prefix = value?.Trim() ?? string.Empty;
        if (prefix.Length > MAX_PREFIX || prefix.StartsWith('/') || prefix.Contains("//", StringComparison.Ordinal) || prefix.Any(char.IsControl))
        {
            return Refuse<string>($"The prefix is at most {MAX_PREFIX} characters, doesn't start with / and has no empty folder (//).", PrefixField);
        }
        return Accept(prefix.Length == 0 || prefix.EndsWith('/') ? prefix : prefix + "/");
    }

    // Whether the folder exists is for Test connection to find out.
    private static BackupRuleResult<BackupDestinationConfig> Folder(FolderDestinationConfig? folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var path = folder.Path?.Trim() ?? string.Empty;
        if (path.Length == 0)
        {
            return RefuseFolder("Enter the folder path.");
        }
        if (path.Any(char.IsControl))
        {
            return RefuseFolder("The folder path can't have control characters.");
        }
        if (!Path.IsPathFullyQualified(path))
        {
            return RefuseFolder("Enter the full path of the folder, starting from the root.");
        }
        if (path.Split(Separators).Contains(".."))
        {
            return RefuseFolder("The folder path can't have a \"..\" part.");
        }
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (string.Equals(full, Path.GetPathRoot(full), StringComparison.Ordinal))
        {
            return RefuseFolder("Choose a folder, not the root of the file system.");
        }
        return Accept(new BackupDestinationConfig(BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig(full)));
    }

    private static BackupRuleResult<BackupDestinationConfig> RefuseFolder(string message)
        => Refuse<BackupDestinationConfig>(message, FolderPathField);

    private static BackupRuleResult<T> Accept<T>(T value) => new(value, null);

    private static BackupRuleResult<T> Refuse<T>(string message, string field) => new(default, new BackupSettingsError(field, message));

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsOneLine(string value) => value.Length <= MAX_KEY && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex BucketPattern();

    [GeneratedRegex(@"^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex IpPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SigningRegionPattern();
}
