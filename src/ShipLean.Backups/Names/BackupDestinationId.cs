using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ShipLean.Backups;

// Which place a run wrote to, so retention prunes only runs of the same destination. A lowercase SHA-256 hex of the
// provider and where it points: for S3 the endpoint (or the region when there is none), the bucket and the prefix, and
// for a folder its full path. The keys are left out, so rotating them keeps the id.
public static class BackupDestinationId
{
    public static string Of(BackupDestinationConfig config)
    {
        var parts = config switch
        {
            { Provider: BackupDestinationConfig.S3Provider, S3: { } s3 } => [config.Provider, s3.EndpointUrl ?? s3.Region, s3.Bucket, s3.Prefix],
            // "/backups" and "/backups/" are one place.
            { Provider: BackupDestinationConfig.FolderProvider, Folder: { } folder } =>
                new[] { config.Provider, Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Path)) },
            _ => throw new ArgumentException($"The {config.Provider} destination has no settings of its own.", nameof(config)),
        };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parts))));
    }
}
